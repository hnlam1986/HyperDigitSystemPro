"""Metadata extractor for 5 standardized TT05/MOD-04 suggested_fields + bbox_norm."""

from __future__ import annotations

import re
import unicodedata

from ..models import FieldBox, OcrLine, OcrPageDetail, SuggestedFields

_SO_KY_HIEU_PATTERNS = [
    re.compile(r"(?:Số|So)\s*[:.]?\s*([0-9]{1,5}\s*/\s*[A-Za-zÀ-ỹ0-9Đđ\-]+)", re.IGNORECASE),
    re.compile(r"\b([0-9]{1,5}/[A-ZĐ]{2,10}-[A-Z0-9Đ]{2,12})\b"),
]

_DATE_VI_RE = re.compile(
    r"ngày\s+(\d{1,2})\s+tháng\s+(\d{1,2})\s+năm\s+(\d{4})",
    re.IGNORECASE,
)
_DATE_NUMERIC_RE = re.compile(r"\b(\d{1,2})[./\-](\d{1,2})[./\-]((?:19|20)\d{2})\b")

_DOC_TYPES = [
    "QUYẾT ĐỊNH",
    "CÔNG VĂN",
    "NGHỊ QUYẾT",
    "THÔNG BÁO",
    "TỜ TRÌNH",
    "BÁO CÁO",
    "CHỈ THỊ",
    "KẾ HOẠCH",
    "BIÊN BẢN",
    "HỢP ĐỒNG",
    "GIẤY CHỨNG NHẬN",
    "GIẤY PHÉP",
    "THÔNG TƯ",
    "QUY CHẾ",
    "QUY ĐỊNH",
    "PHƯƠNG ÁN",
]

_QUOC_HIEU_KEYWORDS = ("cong hoa xa hoi", "doc lap", "tu do", "hanh phuc")
_TRICH_YEU_PREFIX_RE = re.compile(r"^(?:V/v|Về\s+việc)\s*[:.]?\s*(.+)$", re.IGNORECASE)


def _strip_accents(text: str) -> str:
    text = text.replace("đ", "d").replace("Đ", "D")
    return "".join(
        ch for ch in unicodedata.normalize("NFD", text) if unicodedata.category(ch) != "Mn"
    )


def _format_ddmmyyyy(day: str, month: str, year: str) -> str | None:
    d, m, y = int(day), int(month), int(year)
    if 1 <= d <= 31 and 1 <= m <= 12 and 1900 <= y <= 2100:
        return f"{d:02d}/{m:02d}/{y:04d}"
    return None


def _merge_bboxes(boxes: list[list[float]]) -> list[float]:
    x1 = min(b[0] for b in boxes)
    y1 = min(b[1] for b in boxes)
    x2 = max(b[2] for b in boxes)
    y2 = max(b[3] for b in boxes)
    return [round(x1, 6), round(y1, 6), round(x2, 6), round(y2, 6)]


class MetadataExtractor:
    """Extracts 5 snake_case suggested_fields and exact normalized field_boxes for MOD-04."""

    def extract(self, pages: list[OcrPageDetail]) -> tuple[SuggestedFields, list[FieldBox]]:
        if not pages:
            return SuggestedFields(), []

        first_page = pages[0]
        lines = first_page.lines
        page_idx = first_page.doc_page_index

        field_boxes: list[FieldBox] = []

        so_ky_hieu, so_line = self._extract_so_ky_hieu(lines)
        if so_ky_hieu and so_line:
            field_boxes.append(
                FieldBox(
                    field_key="so_ky_hieu",
                    page=page_idx,
                    bbox_norm=so_line.bbox_norm,
                    text=so_ky_hieu,
                    confidence=so_line.confidence,
                )
            )

        ngay_ban_hanh, date_line = self._extract_ngay_ban_hanh(lines)
        if ngay_ban_hanh and date_line:
            field_boxes.append(
                FieldBox(
                    field_key="ngay_ban_hanh",
                    page=page_idx,
                    bbox_norm=date_line.bbox_norm,
                    text=ngay_ban_hanh,
                    confidence=date_line.confidence,
                )
            )

        co_quan, org_lines = self._extract_co_quan_ban_hanh(lines)
        if co_quan and org_lines:
            avg_conf = sum(ln.confidence for ln in org_lines) / len(org_lines)
            field_boxes.append(
                FieldBox(
                    field_key="co_quan_ban_hanh",
                    page=page_idx,
                    bbox_norm=_merge_bboxes([ln.bbox_norm for ln in org_lines]),
                    text=co_quan,
                    confidence=round(avg_conf, 4),
                )
            )

        loai_van_ban, type_line, type_idx = self._extract_loai_van_ban(lines)
        if loai_van_ban and type_line:
            field_boxes.append(
                FieldBox(
                    field_key="loai_van_ban",
                    page=page_idx,
                    bbox_norm=type_line.bbox_norm,
                    text=loai_van_ban,
                    confidence=type_line.confidence,
                )
            )

        trich_yeu, sub_lines = self._extract_trich_yeu(lines, type_idx)
        if trich_yeu and sub_lines:
            avg_conf = sum(ln.confidence for ln in sub_lines) / len(sub_lines)
            field_boxes.append(
                FieldBox(
                    field_key="trich_yeu",
                    page=page_idx,
                    bbox_norm=_merge_bboxes([ln.bbox_norm for ln in sub_lines]),
                    text=trich_yeu,
                    confidence=round(avg_conf, 4),
                )
            )

        suggested = SuggestedFields(
            so_ky_hieu=so_ky_hieu,
            co_quan_ban_hanh=co_quan,
            ngay_ban_hanh=ngay_ban_hanh,
            trich_yeu=trich_yeu,
            loai_van_ban=loai_van_ban,
        )
        return suggested, field_boxes

    @staticmethod
    def _extract_so_ky_hieu(lines: list[OcrLine]) -> tuple[str | None, OcrLine | None]:
        for ln in lines:
            if ln.bbox_norm[1] > 0.45:
                continue
            for pat in _SO_KY_HIEU_PATTERNS:
                m = pat.search(ln.text)
                if m:
                    val = re.sub(r"\s+", "", m.group(1))
                    return val, ln
        return None, None

    @staticmethod
    def _extract_ngay_ban_hanh(lines: list[OcrLine]) -> tuple[str | None, OcrLine | None]:
        for ln in lines:
            if ln.bbox_norm[1] > 0.45:
                continue
            m = _DATE_VI_RE.search(ln.text)
            if m:
                formatted = _format_ddmmyyyy(m.group(1), m.group(2), m.group(3))
                if formatted:
                    return formatted, ln
            m2 = _DATE_NUMERIC_RE.search(ln.text)
            if m2:
                formatted = _format_ddmmyyyy(m2.group(1), m2.group(2), m2.group(3))
                if formatted:
                    return formatted, ln
        return None, None

    @staticmethod
    def _extract_co_quan_ban_hanh(lines: list[OcrLine]) -> tuple[str | None, list[OcrLine]]:
        # Administrative issuing agency sits in top-left quadrant (x1 < 0.48, y1 < 0.22)
        doc_type_norms = {_strip_accents(dt).lower() for dt in _DOC_TYPES}
        candidates: list[OcrLine] = []
        for ln in lines:
            if ln.bbox_norm[1] > 0.22 or ln.bbox_norm[0] > 0.48:
                continue
            norm = _strip_accents(ln.text).lower().strip()
            if any(kw in norm for kw in _QUOC_HIEU_KEYWORDS):
                continue
            # Skip "Số: 123/..." without falsely skipping "Sở Nội vụ" / "Sở Tài chính"
            if re.match(r"^so\s*(?:[:.]|\d)", norm):
                continue
            if any(norm == dt or norm.startswith(dt + " ") for dt in doc_type_norms):
                continue
            if len(ln.text.strip()) >= 3:
                candidates.append(ln)
            if len(candidates) >= 2:
                break
        if not candidates:
            return None, []
        return " - ".join(c.text.strip() for c in candidates), candidates

    @staticmethod
    def _extract_loai_van_ban(lines: list[OcrLine]) -> tuple[str | None, OcrLine | None, int | None]:
        for idx, ln in enumerate(lines):
            if ln.bbox_norm[1] > 0.55:
                continue
            upper = ln.text.strip().upper()
            upper_norm = _strip_accents(upper)
            for doc_type in _DOC_TYPES:
                if upper_norm == _strip_accents(doc_type) or upper_norm.startswith(
                    _strip_accents(doc_type) + " "
                ):
                    return doc_type, ln, idx
        # Công văn often starts with "V/v ..." without explicit "CÔNG VĂN" heading
        for idx, ln in enumerate(lines):
            if ln.bbox_norm[1] <= 0.48 and _TRICH_YEU_PREFIX_RE.match(ln.text.strip()):
                return "CÔNG VĂN", ln, idx
        return None, None, None

    @staticmethod
    def _extract_trich_yeu(
        lines: list[OcrLine],
        type_idx: int | None,
    ) -> tuple[str | None, list[OcrLine]]:
        # Check explicit "V/v:" or "Về việc:" first
        for idx, ln in enumerate(lines):
            if ln.bbox_norm[1] > 0.55:
                continue
            m = _TRICH_YEU_PREFIX_RE.match(ln.text.strip())
            if m:
                collected = [ln]
                text_parts = [m.group(1).strip()]
                if idx + 1 < len(lines):
                    nxt = lines[idx + 1]
                    if nxt.bbox_norm[1] - ln.bbox_norm[3] <= 0.04 and not nxt.text.strip().startswith("Kính gửi"):
                        collected.append(nxt)
                        text_parts.append(nxt.text.strip())
                return " ".join(text_parts).strip(), collected

        # Otherwise take 1-2 lines right below loai_van_ban heading
        if type_idx is not None and type_idx + 1 < len(lines):
            collected = []
            for ln in lines[type_idx + 1 : type_idx + 3]:
                if ln.bbox_norm[1] > 0.60:
                    break
                txt = ln.text.strip()
                if not txt or txt.startswith("Căn cứ") or txt.startswith("Kính gửi"):
                    break
                collected.append(ln)
            if collected:
                return " ".join(c.text.strip() for c in collected), collected

        return None, []
