"""Adaptive 3-layer MRC PDF/A-2b generator with hidden UTF-8 text layer & sRGB ICC fallback."""

from __future__ import annotations

import io
import logging
import os
import zlib
from dataclasses import dataclass, field
from pathlib import Path

import cv2
import numpy as np
import pikepdf
from PIL import Image, ImageCms
from reportlab import rl_config
from reportlab.lib.utils import ImageReader
from reportlab.pdfbase import pdfmetrics
from reportlab.pdfbase.ttfonts import TTFont
from reportlab.pdfgen import canvas

# Disable ASCII85 encoding on JPEG streams so ReportLab writes raw binary /DCTDecode (~25% smaller & higher PSNR)
rl_config.useA85 = 0

from ..errors import WarningCodes
from ..models import OcrPageDetail, PaperSize

logger = logging.getLogger(__name__)

# Area multiplier relative to ISO A4 (210mm x 297mm)
_PAPER_AREA_FACTOR: dict[str, float] = {
    "A4": 1.0,
    "A3": 2.0,
    "A2": 4.0,
    "A1": 8.0,
    "A0": 16.0,
}

# Adaptive MRC compression ladder (step down background quality & scale before touching foreground text)
_MRC_TIERS: list[tuple[int, float, int]] = [
    # (bg_jpeg_quality, bg_downscale_factor, fg_jpeg_quality)
    (82, 0.65, 90),
    (68, 0.50, 82),
    (52, 0.42, 74),
    (38, 0.35, 64),
    (26, 0.30, 52),
    (18, 0.25, 42),
    (14, 0.22, 34),
]

_A4_AREA_SQ_IN = 8.27 * 11.69


@dataclass
class PdfaBuildResult:
    pdf_path: Path
    page_count: int
    total_size_kb: float
    avg_page_size_kb: float
    effective_target_kb: float
    warnings: list[str] = field(default_factory=list)
    used_fallback: bool = False


def compute_effective_target_kb(
    base_a4_target_kb: int,
    paper_size: PaperSize,
    width_px: int,
    height_px: int,
    dpi: int,
) -> float:
    """Apply <=200 KB strictly to A4, and scale proportionally by area for large sheets (A3-A0/maps)."""
    if paper_size in _PAPER_AREA_FACTOR:
        factor = _PAPER_AREA_FACTOR[paper_size]
    else:
        area_sq_in = (width_px / float(max(72, dpi))) * (height_px / float(max(72, dpi)))
        factor = max(1.0, area_sq_in / _A4_AREA_SQ_IN)
    return round(base_a4_target_kb * factor, 2)


def _find_unicode_ttf_font(explicit_path: str | None = None) -> Path | None:
    candidates: list[Path] = []
    if explicit_path:
        candidates.append(Path(explicit_path))
    candidates.extend(
        [
            Path("/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf"),
            Path("/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf"),
            Path("/usr/share/fonts/truetype/noto/NotoSans-Regular.ttf"),
            Path(r"C:\Windows\Fonts\arial.ttf"),
            Path(r"C:\Windows\Fonts\tahoma.ttf"),
            Path(r"C:\Windows\Fonts\times.ttf"),
        ]
    )
    for path in candidates:
        if path.exists():
            return path
    return None


def _build_srgb_icc_bytes() -> bytes:
    profile = ImageCms.createProfile("sRGB")
    cms_profile = ImageCms.ImageCmsProfile(profile)
    return cms_profile.tobytes()


def _separate_mrc_3layer_composite(
    image_rgb: np.ndarray,
    bg_quality: int,
    bg_scale: float,
    fg_quality: int,
) -> bytes:
    """
    3-layer MRC separation preserving 24-bit color (red stamps, signatures, color maps):
      1. Mask layer: adaptive binary mask isolating sharp foreground text/lines/seals.
      2. Background layer: low-frequency color paper smoothed & downsampled aggressively.
      3. Foreground layer: high-DPI crisp color strokes/seals composited cleanly over smoothed bg.
    Returns an optimized RGB 24-bit JPEG byte stream ready for PDF/A-2b embedding.
    """
    h, w = image_rgb.shape[:2]
    gray = cv2.cvtColor(image_rgb, cv2.COLOR_RGB2GRAY)

    # Layer 1: Foreground mask (captures dark text + saturated color stamps/seals)
    text_mask = cv2.adaptiveThreshold(
        gray,
        255,
        cv2.ADAPTIVE_THRESH_GAUSSIAN_C,
        cv2.THRESH_BINARY_INV,
        25,
        14,
    )
    hsv = cv2.cvtColor(image_rgb, cv2.COLOR_RGB2HSV)
    color_stamp_mask = ((hsv[:, :, 1] > 45) & (hsv[:, :, 2] < 235)).astype(np.uint8) * 255
    fg_mask = cv2.bitwise_or(text_mask, color_stamp_mask)
    fg_mask = cv2.morphologyEx(
        fg_mask,
        cv2.MORPH_CLOSE,
        cv2.getStructuringElement(cv2.MORPH_RECT, (2, 2)),
    )

    # Layer 2: Background — smooth out foreground pixels, downsample, re-encode softly
    bg_raw = cv2.medianBlur(image_rgb, 5)
    bg_w = max(32, int(w * bg_scale))
    bg_h = max(32, int(h * bg_scale))
    bg_small = cv2.resize(bg_raw, (bg_w, bg_h), interpolation=cv2.INTER_AREA)
    bg_buf = io.BytesIO()
    Image.fromarray(bg_small, mode="RGB").save(
        bg_buf,
        format="JPEG",
        quality=bg_quality,
        optimize=True,
        subsampling=2,
    )
    bg_buf.seek(0)
    with Image.open(bg_buf) as bg_decoded:
        bg_up = np.asarray(bg_decoded.convert("RGB").resize((w, h), Image.Resampling.BILINEAR))

    # Layer 3: Composite crisp 24-bit foreground strokes onto compressed background
    mask_3c = (fg_mask > 0)[:, :, None]
    composited = np.where(mask_3c, image_rgb, bg_up)

    out_buf = io.BytesIO()
    Image.fromarray(composited, mode="RGB").save(
        out_buf,
        format="JPEG",
        quality=fg_quality,
        optimize=True,
        progressive=False,  # PDF/A-2b prefers baseline DCTDecode
    )
    return out_buf.getvalue()


def _encode_lossless_png_with_flate_size(image_rgb: np.ndarray) -> tuple[bytes, int]:
    """
    Encode RGB 24-bit image as lossless PNG for ReportLab (/FlateDecode embedding)
    and return (png_bytes, estimated_pdf_flate_stream_bytes).
    """
    flate_est = len(zlib.compress(image_rgb.tobytes(), level=6))
    buf = io.BytesIO()
    Image.fromarray(image_rgb, mode="RGB").save(buf, format="PNG", compress_level=6)
    return buf.getvalue(), flate_est


def _select_optimal_page_stream(
    image_rgb: np.ndarray,
    bg_quality: int,
    bg_scale: float,
    fg_quality: int,
    lossless_png: bytes,
    flate_size_bytes: int,
    page_target_kb: float,
) -> bytes:
    """
    Choose lossless Flate (/FlateDecode) over lossy JPEG (/DCTDecode) whenever:
      - lossless Flate is smaller than or equal to the MRC JPEG stream, OR
      - lossless Flate already fits comfortably within 85% of the page size budget
        (preserves 100% crisp text with infinite PSNR on clean text pages).
    """
    if flate_size_bytes <= int(page_target_kb * 1024 * 0.85):
        return lossless_png
    jpeg_bytes = _separate_mrc_3layer_composite(image_rgb, bg_quality, bg_scale, fg_quality)
    if flate_size_bytes <= len(jpeg_bytes):
        return lossless_png
    return jpeg_bytes


def _render_pdf_with_hidden_text(
    page_jpegs: list[tuple[bytes, int, int, int]],
    ocr_pages: list[OcrPageDetail],
    out_pdf_path: Path,
    unicode_font_path: str | None = None,
) -> None:
    """Create a 2-layer PDF (visual image + invisible UTF-8 OCR text layer)."""
    font_name = "Helvetica"
    ttf_path = _find_unicode_ttf_font(unicode_font_path)
    if ttf_path is not None:
        font_name = "Mod02Unicode"
        if font_name not in pdfmetrics.getRegisteredFontNames():
            pdfmetrics.registerFont(TTFont(font_name, str(ttf_path)))

    rl_config.useA85 = 0
    c = canvas.Canvas(str(out_pdf_path), pdfVersion=(1, 7))
    c.setAuthor("HYPERBPO MOD-02 OCR & MRC Engine")
    c.setTitle(out_pdf_path.stem)

    for (jpeg_bytes, w_px, h_px, dpi), ocr_page in zip(page_jpegs, ocr_pages):
        eff_dpi = max(72, dpi)
        page_w_pt = w_px * 72.0 / eff_dpi
        page_h_pt = h_px * 72.0 / eff_dpi
        c.setPageSize((page_w_pt, page_h_pt))

        # Layer A: Visual RGB 24-bit image
        img_reader = ImageReader(io.BytesIO(jpeg_bytes))
        c.drawImage(img_reader, 0, 0, width=page_w_pt, height=page_h_pt, preserveAspectRatio=False)

        # Layer B: Hidden searchable UTF-8 OCR text (render mode 3 = invisible)
        for line in ocr_page.lines:
            text_clean = line.text.strip()
            if not text_clean:
                continue
            x1, y1, x2, y2 = line.bbox_norm
            box_w_pt = max(2.0, (x2 - x1) * page_w_pt)
            box_h_pt = max(4.0, (y2 - y1) * page_h_pt)
            font_size = max(4.0, min(48.0, box_h_pt * 0.74))
            x_pt = x1 * page_w_pt
            # Convert top-left origin bbox_norm to bottom-left PDF coordinate system
            y_pt = max(0.0, page_h_pt - (y2 * page_h_pt) + box_h_pt * 0.20)

            measured_w = pdfmetrics.stringWidth(text_clean, font_name, font_size)
            horiz_scale = 100.0
            if measured_w > 0.5:
                horiz_scale = max(35.0, min(250.0, (box_w_pt / measured_w) * 100.0))

            tx = c.beginText()
            tx.setTextOrigin(x_pt, y_pt)
            tx.setFont(font_name, font_size)
            tx.setHorizScale(horiz_scale)
            tx.setTextRenderMode(3)  # Invisible text for searchable PDF/A
            tx.textOut(text_clean)
            c.drawText(tx)

        c.showPage()
    c.save()


def _finalize_pdfa2b_structure(src_pdf_path: Path, dst_pdf_path: Path, title: str) -> None:
    """Inject sRGB ICC OutputIntent and PDF/A-2b XMP metadata into PDF via pikepdf."""
    srgb_icc = _build_srgb_icc_bytes()
    xmp_packet = f"""<?xpacket begin="\ufeff" id="W5M0MpCehiHzreSzNTczkc9d"?>
<x:xmpmeta xmlns:x="adobe:ns:meta/">
  <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
    <rdf:Description rdf:about=""
        xmlns:pdfaid="http://www.aiim.org/pdfa/ns/id/"
        xmlns:dc="http://purl.org/dc/elements/1.1/"
        xmlns:xmp="http://ns.adobe.com/xap/1.0/"
        xmlns:pdf="http://ns.adobe.com/pdf/1.3/">
      <pdfaid:part>2</pdfaid:part>
      <pdfaid:conformance>B</pdfaid:conformance>
      <dc:title><rdf:Alt><rdf:li xml:lang="x-default">{title}</rdf:li></rdf:Alt></dc:title>
      <xmp:CreatorTool>HYPERBPO MOD-02 MRC PDF/A-2b Engine</xmp:CreatorTool>
      <pdf:Producer>HYPERBPO MOD-02 (pikepdf + ReportLab)</pdf:Producer>
    </rdf:Description>
  </rdf:RDF>
</x:xmpmeta>
<?xpacket end="w"?>""".encode("utf-8")

    with pikepdf.open(src_pdf_path) as pdf:
        icc_stream = pikepdf.Stream(pdf, srgb_icc)
        icc_stream["/N"] = 3
        icc_stream["/Alternate"] = pikepdf.Name("/DeviceRGB")

        output_intent = pikepdf.Dictionary(
            {
                "/Type": pikepdf.Name("/OutputIntent"),
                "/S": pikepdf.Name("/GTS_PDFA1"),
                "/OutputConditionIdentifier": pikepdf.String("sRGB IEC61966-2.1"),
                "/RegistryName": pikepdf.String("http://www.color.org"),
                "/Info": pikepdf.String("sRGB IEC61966-2.1"),
                "/DestOutputProfile": pdf.make_indirect(icc_stream),
            }
        )
        pdf.Root["/OutputIntents"] = pikepdf.Array([pdf.make_indirect(output_intent)])

        xmp_stream = pikepdf.Stream(pdf, xmp_packet)
        xmp_stream["/Type"] = pikepdf.Name("/Metadata")
        xmp_stream["/Subtype"] = pikepdf.Name("/XML")
        pdf.Root["/Metadata"] = pdf.make_indirect(xmp_stream)

        pdf.save(
            dst_pdf_path,
            min_version="1.7",
            linearize=False,
            recompress_flate=True,
            object_stream_mode=pikepdf.ObjectStreamMode.generate,
        )


class AdaptiveMrcPdfaBuilder:
    """Builds adaptive 3-layer MRC PDF/A-2b documents with A4 <=200KB target and ICC fallback."""

    def __init__(self, unicode_font_path: str | None = None) -> None:
        self.unicode_font_path = unicode_font_path

    def build_mrc_pdfa(
        self,
        image_paths: list[Path],
        ocr_pages: list[OcrPageDetail],
        paper_sizes: list[PaperSize],
        output_pdf_path: Path,
        target_max_kb: int = 200,
    ) -> PdfaBuildResult:
        if not image_paths:
            raise ValueError("image_paths must not be empty")

        loaded_pages: list[tuple[np.ndarray, int, int, int, float, bytes, int]] = []
        for idx, img_path in enumerate(image_paths):
            with Image.open(img_path) as im:
                rgb = np.asarray(im.convert("RGB"))
            h_px, w_px = rgb.shape[:2]
            dpi = ocr_pages[idx].dpi if idx < len(ocr_pages) else 300
            p_size: PaperSize = paper_sizes[idx] if idx < len(paper_sizes) else "A4"
            eff_kb = compute_effective_target_kb(target_max_kb, p_size, w_px, h_px, dpi)
            lossless_png, flate_bytes = _encode_lossless_png_with_flate_size(rgb)
            loaded_pages.append((rgb, w_px, h_px, dpi, eff_kb, lossless_png, flate_bytes))

        avg_target_kb = round(sum(item[4] for item in loaded_pages) / len(loaded_pages), 2)
        output_pdf_path.parent.mkdir(parents=True, exist_ok=True)
        raw_tmp = output_pdf_path.with_suffix(".raw.tmp.pdf")

        best_avg_kb = float("inf")
        best_total_kb = 0.0
        for bg_q, bg_scale, fg_q in _MRC_TIERS:
            page_jpegs = [
                (
                    _select_optimal_page_stream(
                        rgb, bg_q, bg_scale, fg_q, lossless_png, flate_bytes, eff_kb
                    ),
                    w_px,
                    h_px,
                    dpi,
                )
                for rgb, w_px, h_px, dpi, eff_kb, lossless_png, flate_bytes in loaded_pages
            ]
            _render_pdf_with_hidden_text(
                page_jpegs,
                ocr_pages,
                raw_tmp,
                unicode_font_path=self.unicode_font_path,
            )
            _finalize_pdfa2b_structure(raw_tmp, output_pdf_path, title=output_pdf_path.stem)
            size_kb = os.path.getsize(output_pdf_path) / 1024.0
            avg_kb = size_kb / len(loaded_pages)
            best_avg_kb = avg_kb
            best_total_kb = size_kb
            if avg_kb <= avg_target_kb:
                break

        raw_tmp.unlink(missing_ok=True)

        warnings: list[str] = []
        if best_avg_kb > avg_target_kb:
            warnings.append(WarningCodes.SIZE_EXCEEDED_WARN)

        return PdfaBuildResult(
            pdf_path=output_pdf_path,
            page_count=len(loaded_pages),
            total_size_kb=round(best_total_kb, 2),
            avg_page_size_kb=round(best_avg_kb, 2),
            effective_target_kb=avg_target_kb,
            warnings=warnings,
            used_fallback=False,
        )

    def build_fallback_icc_pdfa(
        self,
        image_paths: list[Path],
        ocr_pages: list[OcrPageDetail],
        paper_sizes: list[PaperSize],
        output_pdf_path: Path,
        target_max_kb: int = 200,
    ) -> PdfaBuildResult:
        """1x safe non-MRC RGB sRGB ICC PDF/A-2b fallback if veraPDF rejects primary MRC output."""
        page_jpegs: list[tuple[bytes, int, int, int]] = []
        targets: list[float] = []
        for idx, img_path in enumerate(image_paths):
            with Image.open(img_path) as im:
                rgb_im = im.convert("RGB")
                w_px, h_px = rgb_im.size
                buf = io.BytesIO()
                rgb_im.save(buf, format="JPEG", quality=65, optimize=True, progressive=False)
            dpi = ocr_pages[idx].dpi if idx < len(ocr_pages) else 300
            p_size: PaperSize = paper_sizes[idx] if idx < len(paper_sizes) else "A4"
            targets.append(compute_effective_target_kb(target_max_kb, p_size, w_px, h_px, dpi))
            page_jpegs.append((buf.getvalue(), w_px, h_px, dpi))

        avg_target_kb = round(sum(targets) / len(targets), 2)
        raw_tmp = output_pdf_path.with_suffix(".fallback.tmp.pdf")
        _render_pdf_with_hidden_text(
            page_jpegs,
            ocr_pages,
            raw_tmp,
            unicode_font_path=self.unicode_font_path,
        )
        _finalize_pdfa2b_structure(raw_tmp, output_pdf_path, title=output_pdf_path.stem)
        raw_tmp.unlink(missing_ok=True)

        total_kb = os.path.getsize(output_pdf_path) / 1024.0
        avg_kb = total_kb / len(page_jpegs)
        warnings: list[str] = []
        if avg_kb > avg_target_kb:
            warnings.append(WarningCodes.SIZE_EXCEEDED_WARN)

        return PdfaBuildResult(
            pdf_path=output_pdf_path,
            page_count=len(page_jpegs),
            total_size_kb=round(total_kb, 2),
            avg_page_size_kb=round(avg_kb, 2),
            effective_target_kb=avg_target_kb,
            warnings=warnings,
            used_fallback=True,
        )
