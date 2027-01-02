"""Tests for 3-Tier Document Splitter and 5-field TT05 Metadata + bbox_norm Extractor."""

from __future__ import annotations

from pathlib import Path

from mod02_worker.models import ManifestPage, OcrLine, OcrPageDetail
from mod02_worker.pipeline.metadata import MetadataExtractor
from mod02_worker.pipeline.splitter import ThreeTierDocumentSplitter

DUMMY_SHA = "b" * 64


def _make_manifest_page(page_no: int, barcode: bool = False, patch: str | None = None) -> ManifestPage:
    return ManifestPage(
        page_no=page_no,
        object_key=f"P01/B1/{page_no:04d}.tif",
        sha256=DUMMY_SHA,
        barcode_separator=barcode,
        patch_code=patch,
    )


def _make_admin_header_ocr(page_no: int, so: str, doc_type: str, subject: str) -> OcrPageDetail:
    return OcrPageDetail(
        page_no=page_no,
        doc_page_index=1,
        width_px=2480,
        height_px=3508,
        dpi=300,
        language="vi",
        lines=[
            OcrLine(text="ỦY BAN NHÂN DÂN TP. HỒ CHÍ MINH", bbox_norm=[0.05, 0.05, 0.44, 0.08], confidence=0.98),
            OcrLine(text="SỞ NỘI VỤ", bbox_norm=[0.12, 0.09, 0.35, 0.12], confidence=0.97),
            OcrLine(text="CỘNG HÒA XÃ HỘI CHỦ NGHĨA VIỆT NAM", bbox_norm=[0.50, 0.05, 0.94, 0.08], confidence=0.99),
            OcrLine(text="Độc lập - Tự do - Hạnh phúc", bbox_norm=[0.56, 0.09, 0.88, 0.12], confidence=0.98),
            OcrLine(text=f"Số: {so}", bbox_norm=[0.08, 0.15, 0.38, 0.18], confidence=0.96),
            OcrLine(text="TP. Hồ Chí Minh, ngày 30 tháng 12 năm 2026", bbox_norm=[0.52, 0.15, 0.92, 0.18], confidence=0.97),
            OcrLine(text=doc_type, bbox_norm=[0.35, 0.24, 0.65, 0.28], confidence=0.99),
            OcrLine(text=subject, bbox_norm=[0.18, 0.29, 0.82, 0.33], confidence=0.95),
        ],
    )


def _make_continuation_page_ocr(page_no: int, has_signature: bool = False) -> OcrPageDetail:
    lines = [
        OcrLine(text="Điều 2. Tổ chức thực hiện nhiệm vụ số hóa theo Thông tư 05/2025/TT-BNV.", bbox_norm=[0.08, 0.10, 0.90, 0.14], confidence=0.96),
        OcrLine(text="Các phòng ban chuyên môn chịu trách nhiệm thi hành.", bbox_norm=[0.08, 0.16, 0.85, 0.20], confidence=0.95),
    ]
    if has_signature:
        lines.append(OcrLine(text="Nơi nhận: Như Điều 2; Lưu VT.", bbox_norm=[0.08, 0.72, 0.42, 0.76], confidence=0.95))
        lines.append(OcrLine(text="KT. GIÁM ĐỐC", bbox_norm=[0.60, 0.72, 0.88, 0.76], confidence=0.96))
    return OcrPageDetail(
        page_no=page_no,
        doc_page_index=2,
        width_px=2480,
        height_px=3508,
        dpi=300,
        language="vi",
        lines=lines,
    )


def test_three_tier_splitter_barcode_and_nd30_headers() -> None:
    manifest_pages = [
        _make_manifest_page(1),
        _make_manifest_page(2),
        _make_manifest_page(3),  # Tier 2 NĐ 30/2020 header start
        _make_manifest_page(4, barcode=True),  # Tier 1 barcode separator
    ]
    ocr_pages = [
        _make_admin_header_ocr(1, "101/QĐ-SNV", "QUYẾT ĐỊNH", "Về việc ban hành quy trình số hóa"),
        _make_continuation_page_ocr(2, has_signature=True),
        _make_admin_header_ocr(3, "205/TB-SNV", "THÔNG BÁO", "Về việc phân công ca trực KCS"),
        _make_continuation_page_ocr(4),
    ]

    splitter = ThreeTierDocumentSplitter(low_confidence_threshold=0.95)
    segments = splitter.split_batch(manifest_pages, ocr_pages)

    assert len(segments) == 3
    assert segments[0].page_numbers == [1, 2]
    assert segments[1].page_numbers == [3]
    assert segments[1].split_confidence >= 0.97
    assert segments[1].low_confidence_flag is False
    assert segments[2].page_numbers == [4]
    assert segments[2].split_confidence == 0.99


def test_tier3_plugin_and_low_confidence_flag() -> None:
    class FakeClassifier:
        def predict_start_probability(self, page: OcrPageDetail, image_path: Path | None = None) -> float:
            return 0.78 if page.page_no == 2 else 0.10

    manifest_pages = [_make_manifest_page(1), _make_manifest_page(2)]
    ocr_pages = [
        _make_admin_header_ocr(1, "10/BC-SNV", "BÁO CÁO", "Kết quả quý IV"),
        _make_continuation_page_ocr(2),
    ]

    splitter = ThreeTierDocumentSplitter(low_confidence_threshold=0.95, classifier_plugin=FakeClassifier())
    segments = splitter.split_batch(manifest_pages, ocr_pages)

    assert len(segments) == 2
    assert segments[1].low_confidence_flag is True
    assert segments[1].split_confidence < 0.95


def test_metadata_extractor_returns_5_snake_case_fields_and_bboxes() -> None:
    page = _make_admin_header_ocr(
        1,
        "456/QĐ-UBND",
        "QUYẾT ĐỊNH",
        "Về việc phê duyệt dự án số hóa tài liệu lưu trữ",
    )
    extractor = MetadataExtractor()
    suggested, boxes = extractor.extract([page])

    assert suggested.so_ky_hieu == "456/QĐ-UBND"
    assert suggested.co_quan_ban_hanh == "ỦY BAN NHÂN DÂN TP. HỒ CHÍ MINH - SỞ NỘI VỤ"
    assert suggested.ngay_ban_hanh == "30/12/2026"
    assert suggested.loai_van_ban == "QUYẾT ĐỊNH"
    assert suggested.trich_yeu == "Về việc phê duyệt dự án số hóa tài liệu lưu trữ"

    keys = {b.field_key for b in boxes}
    assert keys == {"so_ky_hieu", "co_quan_ban_hanh", "ngay_ban_hanh", "trich_yeu", "loai_van_ban"}
    for b in boxes:
        assert b.page == 1
        assert len(b.bbox_norm) == 4
        assert 0.0 <= b.bbox_norm[0] <= b.bbox_norm[2] <= 1.0
        assert 0.0 <= b.bbox_norm[1] <= b.bbox_norm[3] <= 1.0


def test_respect_mod01_boundaries_skips_tier2_nd30_split_inside_doc() -> None:
    manifest_pages = [
        ManifestPage(page_no=1, object_key="P01/B1/0001.tif", sha256=DUMMY_SHA, mod01_doc_seq=1),
        ManifestPage(page_no=2, object_key="P01/B1/0002.tif", sha256=DUMMY_SHA, mod01_doc_seq=1),
        ManifestPage(page_no=3, object_key="P01/B1/0003.tif", sha256=DUMMY_SHA, mod01_doc_seq=2, manual_doc_start=True),
    ]
    # Page 2 has a full NĐ 30/2020 administrative header (e.g. attached appendix inside Doc 1)
    ocr_pages = [
        _make_admin_header_ocr(1, "101/HĐ-SNV", "HỢP ĐỒNG", "Về việc số hóa"),
        _make_admin_header_ocr(2, "205/QĐ-SNV", "QUYẾT ĐỊNH", "Phụ lục đính kèm bên trong bộ 1"),
        _make_admin_header_ocr(3, "309/TB-SNV", "THÔNG BÁO", "Văn bản thứ 2"),
    ]

    splitter = ThreeTierDocumentSplitter(low_confidence_threshold=0.95)
    # With respect_mod01_boundaries=True -> must NOT split page 2 away from Doc 1!
    segments = splitter.split_batch(manifest_pages, ocr_pages, respect_mod01_boundaries=True)
    assert len(segments) == 2
    assert segments[0].page_numbers == [1, 2]
    assert segments[0].split_confidence == 1.0
    assert segments[0].low_confidence_flag is False
    assert segments[0].signals == ["mod01_preseparated"]
    assert segments[1].page_numbers == [3]

    # With respect_mod01_boundaries=False -> Tier-2 splits page 2 into its own doc (3 segments)
    auto_segments = splitter.split_batch(manifest_pages, ocr_pages, respect_mod01_boundaries=False)
    assert len(auto_segments) == 3


