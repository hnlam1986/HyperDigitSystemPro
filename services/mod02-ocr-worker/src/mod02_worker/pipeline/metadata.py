"""Metadata extractor for 5 standardized TT05/MOD-04 suggested_fields + bbox_norm."""

from __future__ import annotations

import re
import unicodedata

from ..models import FieldBox, OcrLine, OcrPageDetail, SuggestedFields

_SO_KY_HIEU_PATTERNS = [
    re.compile(
        r"(?:Số|So)\s*[:.]?\s*([0-9]{1,5}(?:\s*/\s*[A-Za-zÀ-ỹ0-9Đđ.\-]+)+)",
        re.IGNORECASE,
    ),
    re.compile(
        r"\b([0-9]{1,5}/[A-Z0-9Đ]{2,10}(?:/[A-Z0-9Đ\-]{2,15}|-[A-Z0-9Đ]{2,12}))\b"
    ),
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

_SIGNER_TITLE_KEYWORDS = (
    "TONG GIAM DOC",
    "PHO TONG GIAM DOC",
    "GIAM DOC",
    "PHO GIAM DOC",
    "CHU TICH",
    "PHO CHU TICH",
    "TRUONG PHONG",
    "PHO TRUONG PHONG",
    "BO TRUONG",
    "THU TRUONG",
    "CUC TRUONG",
    "CHI CUC TRUONG",
    "CHANH VAN PHONG",
    "PHO CHANH VAN PHONG",
    "HIEU TRUONG",
    "PHO HIEU TRUONG",
    "THU TRUONG",
    "TRUONG BAN",
    "CHU TICH HDQT",
    "KT.",
    "TM.",
    "TL.",
    "TUQ.",
)
_SIGNER_INSTRUCTION_RE = re.compile(
    r"(?:ky\s*,?\s*ghi\s*ro|dong\s*dau|ho\s*ten|noi\s*nhan|luu\s*:)",
    re.IGNORECASE,
)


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

        # Extract Signer Name & Title from bottom-right signature block of the LAST page
        last_page = pages[-1]
        chuc_vu, chuc_vu_lines, nguoi_ky, nguoi_ky_line = self._extract_signer_and_title(last_page.lines)
        if chuc_vu and chuc_vu_lines:
            avg_conf = sum(ln.confidence for ln in chuc_vu_lines) / len(chuc_vu_lines)
            field_boxes.append(
                FieldBox(
                    field_key="chuc_vu_nguoi_ky",
                    page=last_page.doc_page_index,
                    bbox_norm=_merge_bboxes([ln.bbox_norm for ln in chuc_vu_lines]),
                    text=chuc_vu,
                    confidence=round(avg_conf, 4),
                )
            )
        if nguoi_ky and nguoi_ky_line:
            field_boxes.append(
                FieldBox(
                    field_key="nguoi_ky",
                    page=last_page.doc_page_index,
                    bbox_norm=nguoi_ky_line.bbox_norm,
                    text=nguoi_ky,
                    confidence=nguoi_ky_line.confidence,
                )
            )

        suggested = SuggestedFields(
            so_ky_hieu=so_ky_hieu,
            co_quan_ban_hanh=co_quan,
            ngay_ban_hanh=ngay_ban_hanh,
            trich_yeu=trich_yeu,
            loai_van_ban=loai_van_ban,
            nguoi_ky=nguoi_ky,
            chuc_vu_nguoi_ky=chuc_vu,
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
        # Administrative issuing agency sits in top-left quadrant (x1 < 0.48, y1 < 0.26)
        doc_type_norms = {_strip_accents(dt).lower() for dt in _DOC_TYPES}
        top_left = sorted(
            (ln for ln in lines if ln.bbox_norm[1] <= 0.26 and ln.bbox_norm[0] <= 0.48),
            key=lambda ln: (ln.bbox_norm[1], ln.bbox_norm[0]),
        )
        candidates: list[OcrLine] = []
        for ln in top_left:
            norm = _strip_accents(ln.text).lower().strip()
            if any(kw in norm for kw in _QUOC_HIEU_KEYWORDS):
                continue
            # Stop at "Số: 123/..." without falsely skipping "Sở Nội vụ" / "Sở Tài chính"
            if re.match(r"^so\s*(?:[:.]|\d)", norm):
                if candidates:
                    break
                continue
            if _DATE_VI_RE.search(ln.text) or _DATE_NUMERIC_RE.search(ln.text):
                if candidates:
                    break
                continue
            if any(norm == dt or norm.startswith(dt + " ") for dt in doc_type_norms):
                if candidates:
                    break
                continue
            if candidates and (ln.bbox_norm[1] - candidates[-1].bbox_norm[3]) > 0.045:
                break
            if len(ln.text.strip()) >= 2:
                candidates.append(ln)
            if len(candidates) >= 4:
                break
        if not candidates:
            return None, []
        if len(candidates) == 1:
            return candidates[0].text.strip(), candidates
        if len(candidates) == 2:
            return f"{candidates[0].text.strip()} - {candidates[1].text.strip()}", candidates
        # 3+ lines: line 1 is governing agency, remaining lines form the wrapped issuing unit name
        sub_unit = " ".join(c.text.strip() for c in candidates[1:])
        return f"{candidates[0].text.strip()} - {sub_unit}", candidates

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
        stop_prefixes = ("Kính gửi", "Căn cứ", "Điều 1", "Hôm nay", "BÊN A", "Bên A")

        # Check explicit "V/v:" or "Về việc:" first — preserve FULL text (do NOT strip "Về việc")
        for idx, ln in enumerate(lines):
            if ln.bbox_norm[1] > 0.55:
                continue
            if _TRICH_YEU_PREFIX_RE.match(ln.text.strip()):
                collected = [ln]
                text_parts = [ln.text.strip()]
                for nxt in lines[idx + 1 : idx + 4]:
                    txt = nxt.text.strip()
                    if not txt or nxt.bbox_norm[1] > 0.62:
                        break
                    if (nxt.bbox_norm[1] - collected[-1].bbox_norm[3]) > 0.04:
                        break
                    if any(txt.startswith(p) for p in stop_prefixes):
                        break
                    collected.append(nxt)
                    text_parts.append(txt)
                return " ".join(text_parts).strip(), collected

        # Otherwise take up to 3 lines right below loai_van_ban heading
        if type_idx is not None and type_idx + 1 < len(lines):
            collected = []
            for ln in lines[type_idx + 1 : type_idx + 4]:
                if ln.bbox_norm[1] > 0.62:
                    break
                txt = ln.text.strip()
                if not txt or any(txt.startswith(p) for p in stop_prefixes):
                    break
                if collected and (ln.bbox_norm[1] - collected[-1].bbox_norm[3]) > 0.04:
                    break
                collected.append(ln)
            if collected:
                return " ".join(c.text.strip() for c in collected), collected

        return None, []

    @staticmethod
    def _extract_signer_and_title(
        lines: list[OcrLine],
    ) -> tuple[str | None, list[OcrLine], str | None, OcrLine | None]:
        """Extract chuc_vu_nguoi_ky and nguoi_ky from bottom-right signature block of the last page."""
        # Signature block sits on the right half (x1 >= 0.36) and lower 60% (y1 >= 0.40)
        sig_lines = [
            ln for ln in lines if ln.bbox_norm[0] >= 0.36 and ln.bbox_norm[1] >= 0.40 and ln.text.strip()
        ]
        sig_lines.sort(key=lambda ln: (ln.bbox_norm[1], ln.bbox_norm[0]))
        if not sig_lines:
            return None, [], None, None

        title_lines: list[OcrLine] = []
        title_idx: int | None = None
        for idx, ln in enumerate(sig_lines):
            norm_upper = _strip_accents(ln.text.strip()).upper()
            if _SIGNER_INSTRUCTION_RE.search(norm_upper):
                continue
            if any(kw in norm_upper for kw in _SIGNER_TITLE_KEYWORDS):
                title_lines.append(ln)
                title_idx = idx
                # Handle 2-line delegated title (e.g. "KT. GIÁM ĐỐC" followed by "PHÓ GIÁM ĐỐC")
                if idx + 1 < len(sig_lines):
                    nxt = sig_lines[idx + 1]
                    nxt_norm = _strip_accents(nxt.text.strip()).upper()
                    if (
                        nxt.bbox_norm[1] - ln.bbox_norm[3] <= 0.04
                        and not _SIGNER_INSTRUCTION_RE.search(nxt_norm)
                        and any(kw in nxt_norm for kw in _SIGNER_TITLE_KEYWORDS)
                    ):
                        title_lines.append(nxt)
                        title_idx = idx + 1
                break

        chuc_vu = " ".join(ln.text.strip() for ln in title_lines) if title_lines else None

        # Search below the title (or in bottom-right region) for a proper Vietnamese full name (2-5 words, title-cased)
        search_pool = sig_lines[title_idx + 1 :] if title_idx is not None else sig_lines
        signer_line: OcrLine | None = None
        for ln in reversed(search_pool):
            raw = ln.text.strip()
            norm = _strip_accents(raw)
            if _SIGNER_INSTRUCTION_RE.search(norm):
                continue
            if any(ch.isdigit() for ch in raw):
                continue
            if raw.startswith("(") or raw.startswith("-") or "*" in raw:
                continue
            # Filter out circular red-stamp text (usually ALL CAPS fragments)
            words = [w for w in re.split(r"\s+", raw) if w]
            if not (2 <= len(words) <= 5):
                continue
            if raw == raw.upper():
                continue
            # Proper Vietnamese name: each word starts with an uppercase letter and contains letters
            if all(w[0].isupper() and any(c.isalpha() for c in w) for w in words):
                signer_line = ln
                break

        nguoi_ky = signer_line.text.strip() if signer_line else None
        return chuc_vu, title_lines, nguoi_ky, signer_line
