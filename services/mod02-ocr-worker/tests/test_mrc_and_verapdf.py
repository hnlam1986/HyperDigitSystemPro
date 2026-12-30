"""Tests for 3-layer Adaptive MRC PDF/A-2b builder, size scaling, and veraPDF XML parsing."""

from __future__ import annotations

from pathlib import Path

import numpy as np
import pikepdf
from PIL import Image, ImageDraw

from mod02_worker.errors import WarningCodes
from mod02_worker.models import OcrLine, OcrPageDetail
from mod02_worker.pipeline.mrc_pdfa import AdaptiveMrcPdfaBuilder, compute_effective_target_kb
from mod02_worker.pipeline.verapdf import parse_verapdf_mrr_xml


def _create_synthetic_a4_scan(path: Path, noisy_map: bool = False) -> None:
    # A4 @ 200 DPI = 1654 x 2339 RGB 24-bit
    w, h = 1654, 2339
    if noisy_map:
        rng = np.random.default_rng(42)
        arr = rng.integers(0, 255, size=(h, w, 3), dtype=np.uint8)
        Image.fromarray(arr, mode="RGB").save(path, format="TIFF", compression="tiff_lzw")
        return

    img = Image.new("RGB", (w, h), color=(248, 246, 240))
    draw = ImageDraw.Draw(img)
    # Simulated black text bars + red official seal (24-bit color preservation)
    for y in range(180, 1800, 65):
        draw.rectangle([140, y, 1480, y + 18], fill=(25, 25, 25))
    draw.ellipse([1050, 1850, 1300, 2100], outline=(210, 25, 25), width=8)
    img.save(path, format="TIFF", compression="tiff_lzw")


def test_compute_effective_target_kb_scales_large_formats() -> None:
    assert compute_effective_target_kb(200, "A4", 2480, 3508, 300) == 200.0
    assert compute_effective_target_kb(200, "A3", 3508, 4961, 300) == 400.0
    assert compute_effective_target_kb(200, "A2", 4961, 7016, 300) == 800.0


def test_adaptive_mrc_builds_pdfa2b_under_200kb_with_icc_and_xmp(tmp_path: Path) -> None:
    img_path = tmp_path / "page1.tif"
    _create_synthetic_a4_scan(img_path, noisy_map=False)
    out_pdf = tmp_path / "0000001.pdf"

    ocr_page = OcrPageDetail(
        page_no=1,
        doc_page_index=1,
        width_px=1654,
        height_px=2339,
        dpi=200,
        language="vi",
        lines=[
            OcrLine(text="CỘNG HÒA XÃ HỘI CHỦ NGHĨA VIỆT NAM", bbox_norm=[0.4, 0.05, 0.9, 0.09], confidence=0.99),
            OcrLine(text="Số: 12/QĐ-UBND", bbox_norm=[0.1, 0.12, 0.35, 0.15], confidence=0.97),
        ],
    )

    builder = AdaptiveMrcPdfaBuilder()
    res = builder.build_mrc_pdfa([img_path], [ocr_page], ["A4"], out_pdf, target_max_kb=200)

    assert out_pdf.exists()
    assert res.page_count == 1
    assert res.avg_page_size_kb <= 200.0
    assert res.warnings == []

    # Verify PDF/A-2b OutputIntent & XMP metadata via pikepdf
    with pikepdf.open(out_pdf) as pdf:
        assert len(pdf.pages) == 1
        assert "/OutputIntents" in pdf.Root
        intent = pdf.Root["/OutputIntents"][0]
        assert str(intent["/S"]) == "/GTS_PDFA1"
        assert "/Metadata" in pdf.Root
        xmp_text = bytes(pdf.Root["/Metadata"].read_bytes()).decode("utf-8")
        assert "<pdfaid:part>2</pdfaid:part>" in xmp_text
        assert "<pdfaid:conformance>B</pdfaid:conformance>" in xmp_text


def test_dense_noisy_map_emits_size_exceeded_warn_instead_of_failing(tmp_path: Path) -> None:
    img_path = tmp_path / "dense_map.tif"
    _create_synthetic_a4_scan(img_path, noisy_map=True)
    out_pdf = tmp_path / "0000001.pdf"

    ocr_page = OcrPageDetail(page_no=1, doc_page_index=1, width_px=1654, height_px=2339, dpi=200, lines=[])
    builder = AdaptiveMrcPdfaBuilder()
    res = builder.build_mrc_pdfa([img_path], [ocr_page], ["A4"], out_pdf, target_max_kb=60)

    assert out_pdf.exists()
    assert WarningCodes.SIZE_EXCEEDED_WARN in res.warnings


def test_parse_verapdf_mrr_xml_pass_and_fail() -> None:
    pass_xml = """<?xml version="1.0" encoding="utf-8"?>
    <report><jobs><job>
      <validationReport profileName="PDF/A-2B validation profile" isCompliant="true">
        <details passedRules="102" failedRules="0"/>
      </validationReport>
    </job></jobs></report>"""
    ok = parse_verapdf_mrr_xml(pass_xml, profile="2b")
    assert ok.is_valid is True
    assert ok.failed_rules == []

    fail_xml = """<?xml version="1.0" encoding="utf-8"?>
    <report><jobs><job>
      <validationReport profileName="PDF/A-2B validation profile" isCompliant="false">
        <details passedRules="100" failedRules="1">
          <rule specification="ISO 19005-2:2011" clause="6.2.4" testNumber="1" status="failed"/>
        </details>
      </validationReport>
    </job></jobs></report>"""
    bad = parse_verapdf_mrr_xml(fail_xml, profile="2b")
    assert bad.is_valid is False
    assert bad.failed_rules == ["ISO 19005-2:2011:6.2.4#1"]

