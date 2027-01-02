"""3-Tier Automatic Document Splitter (Barcode/Patch -> NĐ 30/2020 Rules -> Layout/ONNX Classifier)."""

from __future__ import annotations

import logging
import re
import unicodedata
from dataclasses import dataclass, field
from pathlib import Path
from typing import Protocol

import numpy as np

from ..models import ManifestPage, OcrPageDetail

logger = logging.getLogger(__name__)

_QUOC_HIEU_RE = re.compile(r"cong\s+hoa\s+xa\s+hoi\s+chu\s+nghia\s+viet\s+nam", re.IGNORECASE)
_TIEU_NGU_RE = re.compile(r"doc\s+lap\s*[-–—]\s*tu\s+do\s*[-–—]\s*hanh\s+phuc", re.IGNORECASE)
_SO_KY_HIEU_RE = re.compile(r"\bso\s*[:.]?\s*[0-9]{1,5}\s*/\s*[A-Za-z0-9\-]+", re.IGNORECASE)
_DOC_TYPE_HEADER_RE = re.compile(
    r"^\s*(quyet\s+dinh|cong\s+van|nghi\s+quyet|thong\s+bao|to\s+trinh|bao\s+cao|"
    r"chi\s+thi|ke\s+hoach|bien\s+ban|hop\s+dong|giay\s+chung\s+nhan|giay\s+phep|"
    r"phuong\s+an|chuong\s+trinh|quy\s+che|quy\s+dinh|thong\s+tu)\b",
    re.IGNORECASE,
)
_CLOSING_SIGN_RE = re.compile(
    r"\b(noi\s+nhan|kt\.\s*|tm\.\s*|chu\s+tich|giam\s+doc|thu\s+truong|ky\s+ten|da\s+ky)\b",
    re.IGNORECASE,
)


def _strip_accents(text: str) -> str:
    text = text.replace("đ", "d").replace("Đ", "D")
    decomposed = unicodedata.normalize("NFD", text)
    return "".join(ch for ch in decomposed if unicodedata.category(ch) != "Mn")


class PageClassifierPlugin(Protocol):
    """Tier-3 ONNX Page Classifier plugin interface (returns probability page is doc start)."""

    def predict_start_probability(
        self,
        page: OcrPageDetail,
        image_path: Path | None = None,
    ) -> float: ...


class OnnxPageClassifier:
    """Optional Tier-3 ONNX classifier wrapper for page boundary classification."""

    def __init__(self, model_path: Path) -> None:
        self.model_path = model_path
        self._session = None
        if model_path.exists():
            try:
                import onnxruntime as ort

                self._session = ort.InferenceSession(
                    str(model_path),
                    providers=["CPUExecutionProvider"],
                )
                logger.info("Loaded Tier-3 ONNX page classifier: %s", model_path)
            except Exception as exc:
                logger.warning("Failed loading page classifier %s: %s", model_path, exc)

    @property
    def is_loaded(self) -> bool:
        return self._session is not None

    def predict_start_probability(
        self,
        page: OcrPageDetail,
        image_path: Path | None = None,
    ) -> float:
        if self._session is None:
            return 0.0
        features = _extract_layout_feature_vector(page)
        inp_name = self._session.get_inputs()[0].name
        out = self._session.run(None, {inp_name: features[None, :]})[0]
        prob = float(np.ravel(out)[-1])
        return max(0.0, min(1.0, prob))


def _extract_layout_feature_vector(page: OcrPageDetail) -> np.ndarray:
    """Extract normalized structural layout features for Tier-3 scoring / ONNX classifier."""
    total_lines = len(page.lines)
    if total_lines == 0:
        return np.zeros(6, dtype=np.float32)
    top_lines = [ln for ln in page.lines if ln.bbox_norm[1] <= 0.35]
    bottom_lines = [ln for ln in page.lines if ln.bbox_norm[1] >= 0.70]
    upper_ratio = len(top_lines) / float(total_lines)
    lower_ratio = len(bottom_lines) / float(total_lines)
    first_y = min(ln.bbox_norm[1] for ln in page.lines)
    centered_top = sum(
        1
        for ln in top_lines
        if abs(((ln.bbox_norm[0] + ln.bbox_norm[2]) / 2.0) - 0.5) <= 0.22
    )
    centered_ratio = centered_top / float(max(1, len(top_lines)))
    uppercase_top = sum(1 for ln in top_lines if ln.text.isupper() and len(ln.text) >= 4)
    uppercase_ratio = uppercase_top / float(max(1, len(top_lines)))
    return np.array(
        [
            min(1.0, total_lines / 40.0),
            upper_ratio,
            lower_ratio,
            first_y,
            centered_ratio,
            uppercase_ratio,
        ],
        dtype=np.float32,
    )


@dataclass
class DocumentSegment:
    """A contiguous slice of batch pages forming one logical archival document."""

    start_index: int  # 0-based index into batch pages
    end_index: int    # inclusive 0-based index
    page_numbers: list[int]
    split_confidence: float
    low_confidence_flag: bool
    signals: list[str] = field(default_factory=list)


class ThreeTierDocumentSplitter:
    """
    Combines 3 signal tiers per SRS v3.3 Section 5.2:
      - Tier 1: Barcode / Patch-code / manual separator from MOD-01 manifest (confidence 0.99)
      - Tier 2: Vietnamese administrative document header rules per NĐ 30/2020/NĐ-CP
      - Tier 3: Layout feature scorer + pluggable ONNX PageClassifierPlugin
    """

    def __init__(
        self,
        low_confidence_threshold: float = 0.95,
        classifier_plugin: PageClassifierPlugin | None = None,
    ) -> None:
        self.low_confidence_threshold = low_confidence_threshold
        self.classifier_plugin = classifier_plugin

    def split_batch(
        self,
        manifest_pages: list[ManifestPage],
        ocr_pages: list[OcrPageDetail],
        image_paths: list[Path] | None = None,
        respect_mod01_boundaries: bool = False,
    ) -> list[DocumentSegment]:
        if not manifest_pages:
            return []
        if len(manifest_pages) != len(ocr_pages):
            raise ValueError("manifest_pages and ocr_pages must have equal length")

        if respect_mod01_boundaries:
            return self._split_strict_mod01_boundaries(manifest_pages)

        boundaries: list[tuple[int, float, list[str]]] = [(0, 0.99, ["batch_first_page"])]

        for idx in range(1, len(manifest_pages)):
            mp = manifest_pages[idx]
            ocr = ocr_pages[idx]
            prev_ocr = ocr_pages[idx - 1]
            img_path = image_paths[idx] if image_paths and idx < len(image_paths) else None

            is_start, conf, signals = self._evaluate_page_boundary(mp, ocr, prev_ocr, img_path)
            if is_start:
                boundaries.append((idx, conf, signals))

        segments: list[DocumentSegment] = []
        for b_idx, (start_idx, conf, signals) in enumerate(boundaries):
            end_idx = (
                boundaries[b_idx + 1][0] - 1
                if b_idx + 1 < len(boundaries)
                else len(manifest_pages) - 1
            )
            page_nums = [manifest_pages[i].page_no for i in range(start_idx, end_idx + 1)]
            segments.append(
                DocumentSegment(
                    start_index=start_idx,
                    end_index=end_idx,
                    page_numbers=page_nums,
                    split_confidence=round(conf, 4),
                    low_confidence_flag=conf < self.low_confidence_threshold,
                    signals=signals,
                )
            )
        return segments

    @staticmethod
    def _split_strict_mod01_boundaries(manifest_pages: list[ManifestPage]) -> list[DocumentSegment]:
        """Honor 100% of MOD-01 pre-separated document boundaries and bypass Tier-2/Tier-3 splitting."""
        has_doc_seq = any(mp.mod01_doc_seq is not None for mp in manifest_pages)
        boundaries: list[int] = [0]
        for idx in range(1, len(manifest_pages)):
            mp = manifest_pages[idx]
            prev_mp = manifest_pages[idx - 1]
            if has_doc_seq and mp.mod01_doc_seq is not None and prev_mp.mod01_doc_seq is not None:
                if mp.mod01_doc_seq != prev_mp.mod01_doc_seq:
                    boundaries.append(idx)
            elif mp.manual_doc_start or mp.barcode_separator or mp.patch_code:
                boundaries.append(idx)

        segments: list[DocumentSegment] = []
        for b_idx, start_idx in enumerate(boundaries):
            end_idx = (
                boundaries[b_idx + 1] - 1
                if b_idx + 1 < len(boundaries)
                else len(manifest_pages) - 1
            )
            page_nums = [manifest_pages[i].page_no for i in range(start_idx, end_idx + 1)]
            segments.append(
                DocumentSegment(
                    start_index=start_idx,
                    end_index=end_idx,
                    page_numbers=page_nums,
                    split_confidence=1.0,
                    low_confidence_flag=False,
                    signals=["mod01_preseparated"],
                )
            )
        return segments

    def _evaluate_page_boundary(
        self,
        mp: ManifestPage,
        ocr: OcrPageDetail,
        prev_ocr: OcrPageDetail,
        image_path: Path | None,
    ) -> tuple[bool, float, list[str]]:
        signals: list[str] = []

        # Tier 1: Explicit Barcode / Patch-code / Manual split from MOD-01
        if mp.barcode_separator or mp.patch_code or mp.manual_doc_start:
            if mp.barcode_separator:
                signals.append(f"tier1_barcode:{mp.barcode_value or 'separator'}")
            if mp.patch_code:
                signals.append(f"tier1_patch_code:{mp.patch_code}")
            if mp.manual_doc_start:
                signals.append("tier1_manual_start")
            return True, 0.99, signals

        # Tier 2: Administrative header rules (NĐ 30/2020/NĐ-CP) in top 40% of page
        top_text_lines = [ln.text for ln in ocr.lines if ln.bbox_norm[1] <= 0.40]
        top_norm = _strip_accents("\n".join(top_text_lines))

        tier2_score = 0.0
        if _QUOC_HIEU_RE.search(top_norm):
            tier2_score += 0.55
            signals.append("tier2_quoc_hieu")
        if _TIEU_NGU_RE.search(top_norm):
            tier2_score += 0.30
            signals.append("tier2_tieu_ngu")
        if _SO_KY_HIEU_RE.search(top_norm):
            tier2_score += 0.25
            signals.append("tier2_so_ky_hieu")
        if any(_DOC_TYPE_HEADER_RE.search(_strip_accents(t)) for t in top_text_lines):
            tier2_score += 0.20
            signals.append("tier2_doc_type_heading")

        # Previous page closing signature block boosts confidence
        prev_bottom = _strip_accents(
            "\n".join(ln.text for ln in prev_ocr.lines if ln.bbox_norm[1] >= 0.65)
        )
        if _CLOSING_SIGN_RE.search(prev_bottom):
            tier2_score += 0.12
            signals.append("tier2_prev_closing_signature")

        tier2_prob = min(0.985, tier2_score)

        # Tier 3: Layout feature scorer + optional ONNX PageClassifierPlugin
        feats = _extract_layout_feature_vector(ocr)
        layout_score = float(0.45 * feats[4] + 0.35 * feats[5] + 0.20 * (1.0 - min(1.0, feats[3] * 2.0)))
        layout_score = max(0.0, min(0.95, layout_score))

        onnx_prob = 0.0
        if self.classifier_plugin is not None:
            onnx_prob = self.classifier_plugin.predict_start_probability(ocr, image_path)
            if onnx_prob > 0.0:
                signals.append(f"tier3_onnx:{onnx_prob:.2f}")

        if tier2_prob >= 0.70:
            # Strong NĐ 30/2020 header match; blend slightly with Tier 3 if available
            conf = max(tier2_prob, 0.85 * tier2_prob + 0.15 * max(layout_score, onnx_prob))
            conf = min(0.985, conf)
            return True, conf, signals

        if onnx_prob >= 0.65:
            conf = min(0.97, 0.70 * onnx_prob + 0.30 * max(tier2_prob, layout_score))
            signals.append("tier3_classifier_split")
            return True, conf, signals

        # Borderline case: moderate Tier 2 + strong layout header structure -> split with low_confidence_flag
        combined = 0.65 * tier2_prob + 0.35 * layout_score
        if combined >= 0.55 and tier2_prob >= 0.35:
            signals.append(f"tier3_layout_borderline:{layout_score:.2f}")
            return True, min(0.94, combined + 0.25), signals

        return False, 0.0, []

