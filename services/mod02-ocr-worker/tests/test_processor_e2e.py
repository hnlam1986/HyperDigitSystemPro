"""End-to-end tests for BatchJobProcessor, SHA-256 verification, veraPDF fallback, CANCEL_JOB & hot-reload."""

from __future__ import annotations

import json
from pathlib import Path
from typing import Any

import pytest
from PIL import Image, ImageDraw

from mod02_worker.config import WorkerSettings
from mod02_worker.control import ControlPlane
from mod02_worker.errors import (
    ChecksumMismatchError,
    ErrorCodes,
    VeraPdfValidationError,
    WarningCodes,
)
from mod02_worker.models import LanguageCode, OcrJobInbound, OcrLine, OcrPageDetail, ReplaceDocTarget
from mod02_worker.pipeline.metadata import MetadataExtractor
from mod02_worker.pipeline.mrc_pdfa import AdaptiveMrcPdfaBuilder
from mod02_worker.pipeline.splitter import ThreeTierDocumentSplitter
from mod02_worker.pipeline.verapdf import VeraPdfResult
from mod02_worker.processor import BatchJobProcessor
from mod02_worker.storage import sha256_bytes, sha256_file


class FakeRedis:
    def __init__(self) -> None:
        self.store: dict[str, str] = {}
        self.ttls: dict[str, int | None] = {}

    def get(self, key: str) -> str | None:
        return self.store.get(key)

    def set(self, key: str, value: str, ex: int | None = None) -> bool:
        self.store[key] = value
        self.ttls[key] = ex
        return True


class FakeAlertPublisher:
    def __init__(self) -> None:
        self.messages: list[tuple[str, dict[str, Any]]] = []

    def publish_control(self, routing_key: str, payload: dict[str, Any]) -> None:
        self.messages.append((routing_key, payload))


class FakeStorageClient:
    def __init__(self) -> None:
        self.objects: dict[tuple[str, str], bytes] = {}
        self.deleted: list[tuple[str, str]] = []

    def put_raw(self, bucket: str, key: str, data: bytes) -> str:
        self.objects[(bucket, key)] = data
        return sha256_bytes(data)

    def get_json(self, bucket: str, object_key: str) -> dict[str, Any]:
        return json.loads(self.objects[(bucket, object_key)].decode("utf-8"))

    def download_and_verify(
        self,
        bucket: str,
        object_key: str,
        dest_path: Path,
        expected_sha256: str,
        page_no: int,
    ) -> Path:
        data = self.objects[(bucket, object_key)]
        dest_path.parent.mkdir(parents=True, exist_ok=True)
        dest_path.write_bytes(data)
        actual = sha256_file(dest_path)
        if actual.lower() != expected_sha256.lower():
            dest_path.unlink(missing_ok=True)
            raise ChecksumMismatchError(page_no, object_key, expected_sha256, actual)
        return dest_path

    def upload_file(
        self,
        bucket: str,
        object_key: str,
        local_path: Path,
        content_type: str = "application/octet-stream",
    ) -> str:
        data = local_path.read_bytes()
        self.objects[(bucket, object_key)] = data
        return sha256_bytes(data)

    def upload_bytes(
        self,
        bucket: str,
        object_key: str,
        data: bytes,
        content_type: str = "application/octet-stream",
    ) -> str:
        self.objects[(bucket, object_key)] = data
        return sha256_bytes(data)

    def delete_objects(self, bucket: str, object_keys: list[str]) -> None:
        for key in object_keys:
            self.objects.pop((bucket, key), None)
            self.deleted.append((bucket, key))


class FakeOcrPipeline:
    def __init__(self, page_lines_map: dict[int, list[OcrLine]]) -> None:
        self._map = page_lines_map
        self.processed_page_nos: list[int] = []

    def process_page(
        self,
        image_path: Path,
        page_no: int,
        doc_page_index: int,
        dpi: int,
        languages: list[LanguageCode],
    ) -> OcrPageDetail:
        self.processed_page_nos.append(page_no)
        with Image.open(image_path) as im:
            w, h = im.size
        return OcrPageDetail(
            page_no=page_no,
            doc_page_index=doc_page_index,
            width_px=w,
            height_px=h,
            dpi=dpi,
            language="vi",
            lines=self._map.get(page_no, []),
        )


class SequenceValidator:
    def __init__(self, results: list[bool]) -> None:
        self._results = list(results)
        self.calls = 0

    def is_available(self) -> bool:
        return True

    def validate(self, pdf_path: Path) -> VeraPdfResult:
        idx = min(self.calls, len(self._results) - 1)
        self.calls += 1
        ok = self._results[idx]
        return VeraPdfResult(
            is_valid=ok,
            profile="2b",
            failed_rules=[] if ok else ["ISO 19005-2:6.2.4"],
            summary="OK" if ok else "Failed rule 6.2.4",
        )


def _make_tiff_bytes(tmp_path: Path, name: str) -> bytes:
    p = tmp_path / name
    img = Image.new("RGB", (1240, 1754), color=(252, 252, 250))
    draw = ImageDraw.Draw(img)
    draw.rectangle([100, 120, 1100, 145], fill=(30, 30, 30))
    draw.rectangle([100, 200, 900, 225], fill=(30, 30, 30))
    img.save(p, format="TIFF", compression="tiff_lzw")
    return p.read_bytes()


def _seed_batch(
    tmp_path: Path,
    storage: FakeStorageClient,
    corrupt_page2_sha: bool = False,
) -> tuple[OcrJobInbound, dict[int, list[OcrLine]]]:
    p1_bytes = _make_tiff_bytes(tmp_path, "p1.tif")
    p2_bytes = _make_tiff_bytes(tmp_path, "p2.tif")
    p3_bytes = _make_tiff_bytes(tmp_path, "p3.tif")

    s1 = storage.put_raw("raw-scan", "P01/B100/0001.tif", p1_bytes)
    s2 = storage.put_raw("raw-scan", "P01/B100/0002.tif", p2_bytes)
    s3 = storage.put_raw("raw-scan", "P01/B100/0003.tif", p3_bytes)

    manifest = {
        "batch_id": "B100",
        "phong_code": "P01",
        "hoso_code": "HS100",
        "idempotency_key": "idem-B100",
        "dpi": 200,
        "color_depth": 24,
        "pages": [
            {"page_no": 1, "object_key": "P01/B100/0001.tif", "sha256": s1, "paper_size": "A4"},
            {
                "page_no": 2,
                "object_key": "P01/B100/0002.tif",
                "sha256": ("0" * 64) if corrupt_page2_sha else s2,
                "paper_size": "A4",
            },
            {
                "page_no": 3,
                "object_key": "P01/B100/0003.tif",
                "sha256": s3,
                "paper_size": "A4",
                "barcode_separator": True,
                "barcode_value": "SEP-002",
            },
        ],
    }
    storage.put_raw("raw-scan", "P01/B100/manifest.json", json.dumps(manifest).encode("utf-8"))

    ocr_map = {
        1: [
            OcrLine(text="SỞ NỘI VỤ TP.HCM", bbox_norm=[0.06, 0.05, 0.42, 0.08], confidence=0.98),
            OcrLine(text="CỘNG HÒA XÃ HỘI CHỦ NGHĨA VIỆT NAM", bbox_norm=[0.50, 0.05, 0.94, 0.08], confidence=0.99),
            OcrLine(text="Số: 88/QĐ-SNV", bbox_norm=[0.08, 0.14, 0.35, 0.17], confidence=0.97),
            OcrLine(text="TP.HCM, ngày 15 tháng 12 năm 2026", bbox_norm=[0.55, 0.14, 0.92, 0.17], confidence=0.97),
            OcrLine(text="QUYẾT ĐỊNH", bbox_norm=[0.38, 0.24, 0.62, 0.27], confidence=0.99),
            OcrLine(text="Về việc triển khai MOD-02", bbox_norm=[0.20, 0.29, 0.80, 0.32], confidence=0.96),
        ],
        2: [
            OcrLine(text="Điều 2. Hiệu lực thi hành.", bbox_norm=[0.08, 0.12, 0.70, 0.15], confidence=0.96),
            OcrLine(text="Nơi nhận: Lưu VT.", bbox_norm=[0.08, 0.76, 0.35, 0.79], confidence=0.95),
        ],
        3: [
            OcrLine(text="SỞ TÀI CHÍNH", bbox_norm=[0.06, 0.05, 0.38, 0.08], confidence=0.97),
            OcrLine(text="Số: 99/TB-STC", bbox_norm=[0.08, 0.14, 0.35, 0.17], confidence=0.98),
            OcrLine(text="Ngày 20/12/2026", bbox_norm=[0.60, 0.14, 0.88, 0.17], confidence=0.96),
            OcrLine(text="THÔNG BÁO", bbox_norm=[0.38, 0.24, 0.62, 0.27], confidence=0.98),
            OcrLine(text="Về việc bàn giao hồ sơ", bbox_norm=[0.20, 0.29, 0.80, 0.32], confidence=0.95),
        ],
    }

    job = OcrJobInbound(
        job_id="job-e2e-1",
        batch_id="B100",
        phong_code="P01",
        hoso_code="HS100",
        manifest_key="P01/B100/manifest.json",
        idempotency_key="idem-B100",
        languages=["vi", "en"],
    )
    return job, ocr_map


def test_processor_happy_path_splits_and_uploads_pdfa_and_ocr_json(tmp_path: Path) -> None:
    storage = FakeStorageClient()
    fake_redis = FakeRedis()
    settings = WorkerSettings(NODE_ID="ocr-node-test", NVME_TMP_DIR=tmp_path / "nvme")
    control = ControlPlane(settings, redis_client=fake_redis, verapdf_available=True)
    job, ocr_map = _seed_batch(tmp_path, storage)

    processor = BatchJobProcessor(
        settings=settings,
        storage=storage,
        control=control,
        ocr_pipeline=FakeOcrPipeline(ocr_map),  # type: ignore[arg-type]
        splitter=ThreeTierDocumentSplitter(low_confidence_threshold=0.95),
        metadata_extractor=MetadataExtractor(),
        pdfa_builder=AdaptiveMrcPdfaBuilder(),
        pdfa_validator=SequenceValidator([True, True]),
    )

    result = processor.process_job(job)

    assert result.status == "COMPLETED"
    assert len(result.documents) == 2
    assert result.documents[0].doc_seq == "0000001"
    assert result.documents[0].page_range == [1, 2]
    assert result.documents[0].pdfa_object_key == "P01/HS100/0000001.pdf"
    assert result.documents[0].ocr_json_key == "P01/HS100/0000001.ocr.json"
    assert result.documents[0].suggested_fields.so_ky_hieu == "88/QĐ-SNV"
    assert result.documents[0].suggested_fields.ngay_ban_hanh == "15/12/2026"

    assert result.documents[1].doc_seq == "0000002"
    assert result.documents[1].page_range == [3, 3]
    assert result.documents[1].suggested_fields.so_ky_hieu == "99/TB-STC"

    # Both PDF/A and ocr.json exist in pdfa-clean and NVMe scratch was cleaned
    assert ("pdfa-clean", "P01/HS100/0000001.pdf") in storage.objects
    assert ("pdfa-clean", "P01/HS100/0000001.ocr.json") in storage.objects
    assert ("pdfa-clean", "P01/HS100/0000002.pdf") in storage.objects
    assert not (settings.nvme_tmp_dir / job.job_id).exists()


def test_processor_checksum_mismatch_raises_dlq_error(tmp_path: Path) -> None:
    storage = FakeStorageClient()
    fake_redis = FakeRedis()
    settings = WorkerSettings(NODE_ID="ocr-node-test", NVME_TMP_DIR=tmp_path / "nvme")
    control = ControlPlane(settings, redis_client=fake_redis)
    job, ocr_map = _seed_batch(tmp_path, storage, corrupt_page2_sha=True)

    processor = BatchJobProcessor(
        settings=settings,
        storage=storage,
        control=control,
        ocr_pipeline=FakeOcrPipeline(ocr_map),  # type: ignore[arg-type]
        splitter=ThreeTierDocumentSplitter(),
        metadata_extractor=MetadataExtractor(),
        pdfa_builder=AdaptiveMrcPdfaBuilder(),
        pdfa_validator=SequenceValidator([True]),
    )

    with pytest.raises(ChecksumMismatchError) as exc_info:
        processor.process_job(job)

    assert exc_info.value.code == ErrorCodes.ERR_CHECKSUM_MISMATCH
    assert not (settings.nvme_tmp_dir / job.job_id).exists()


def test_processor_verapdf_fallback_pass_and_double_fail_dlq(tmp_path: Path) -> None:
    storage = FakeStorageClient()
    fake_redis = FakeRedis()
    settings = WorkerSettings(NODE_ID="ocr-node-test", NVME_TMP_DIR=tmp_path / "nvme")
    control = ControlPlane(settings, redis_client=fake_redis)
    job, ocr_map = _seed_batch(tmp_path, storage)

    # Doc 1 fails primary -> passes 1x ICC sRGB fallback; Doc 2 passes immediately
    validator_recover = SequenceValidator([False, True, True])
    processor = BatchJobProcessor(
        settings=settings,
        storage=storage,
        control=control,
        ocr_pipeline=FakeOcrPipeline(ocr_map),  # type: ignore[arg-type]
        splitter=ThreeTierDocumentSplitter(),
        metadata_extractor=MetadataExtractor(),
        pdfa_builder=AdaptiveMrcPdfaBuilder(),
        pdfa_validator=validator_recover,
    )
    res = processor.process_job(job)
    assert res.status == "COMPLETED"
    assert validator_recover.calls == 3

    # Doc 1 fails both primary and fallback -> ERR_VERAPDF_FAILED
    validator_fail = SequenceValidator([False, False])
    processor_fail = BatchJobProcessor(
        settings=settings,
        storage=storage,
        control=control,
        ocr_pipeline=FakeOcrPipeline(ocr_map),  # type: ignore[arg-type]
        splitter=ThreeTierDocumentSplitter(),
        metadata_extractor=MetadataExtractor(),
        pdfa_builder=AdaptiveMrcPdfaBuilder(),
        pdfa_validator=validator_fail,
    )
    with pytest.raises(VeraPdfValidationError) as exc_info:
        processor_fail.process_job(job)
    assert exc_info.value.code == ErrorCodes.ERR_VERAPDF_FAILED


def test_processor_cancel_job_rolls_back_partial_uploads_and_cleans_nvme(tmp_path: Path) -> None:
    storage = FakeStorageClient()
    fake_redis = FakeRedis()
    settings = WorkerSettings(NODE_ID="ocr-node-test", NVME_TMP_DIR=tmp_path / "nvme")
    control = ControlPlane(settings, redis_client=fake_redis)
    job, ocr_map = _seed_batch(tmp_path, storage)

    # Trigger CANCEL_JOB right after Document 1 uploads to pdfa-clean (before Document 2 starts)
    orig_upload_bytes = storage.upload_bytes

    def cancel_after_first_doc(bucket: str, object_key: str, data: bytes, content_type: str = "") -> str:
        digest = orig_upload_bytes(bucket, object_key, data, content_type)
        if object_key.endswith("0000001.ocr.json"):
            fake_redis.set(settings.redis_cancel_key(job.job_id), json.dumps({"reason": "Operator cancelled batch"}))
        return digest

    storage.upload_bytes = cancel_after_first_doc  # type: ignore[method-assign]

    processor = BatchJobProcessor(
        settings=settings,
        storage=storage,
        control=control,
        ocr_pipeline=FakeOcrPipeline(ocr_map),  # type: ignore[arg-type]
        splitter=ThreeTierDocumentSplitter(),
        metadata_extractor=MetadataExtractor(),
        pdfa_builder=AdaptiveMrcPdfaBuilder(),
        pdfa_validator=SequenceValidator([True, True]),
    )

    result = processor.process_job(job)

    assert result.status == "CANCELLED"
    assert result.documents == []
    assert "Operator cancelled batch" in (result.error_message or "")
    # Partial uploads for doc 1 must be rolled back from pdfa-clean
    assert ("pdfa-clean", "P01/HS100/0000001.pdf") not in storage.objects
    assert ("pdfa-clean", "P01/HS100/0000001.ocr.json") not in storage.objects
    assert ("pdfa-clean", "P01/HS100/0000001.pdf") in storage.deleted
    assert not (settings.nvme_tmp_dir / job.job_id).exists()


def test_control_plane_hot_reload_self_clamps_and_emits_ack_and_warn(tmp_path: Path) -> None:
    fake_redis = FakeRedis()
    alerts = FakeAlertPublisher()
    settings = WorkerSettings(NODE_ID="ocr-node-09", NVME_TMP_DIR=tmp_path / "nvme")
    control = ControlPlane(settings, redis_client=fake_redis, alert_publisher=alerts)

    ok, effective, reasons = control.apply_hot_reload_config(
        {
            "max_processes": 999,
            "cpu_cores_affinity": "0-127",
            "queue_prefetch": 5000,
            "schedule_window": "07:00-23:00",
            "accept_new_jobs": False,
            "config_version": 2,
            "updated_by": "ops_admin",
        }
    )

    assert ok is True
    assert effective.accept_new_jobs is False
    assert control.current_status() == "DRAIN"
    assert len(reasons) >= 1

    # Persisted to Redis & published heartbeat with TTL 30s
    assert fake_redis.get("mod02:worker:ocr-node-09:config") is not None
    control.publish_heartbeat_once()
    assert fake_redis.get("mod02:worker:ocr-node-09:heartbeat") is not None
    assert fake_redis.ttls["mod02:worker:ocr-node-09:heartbeat"] == 30

    # Emitted WARN alert and APPLIED ack on ops.control.topic routing keys
    routing_keys = [rk for rk, _ in alerts.messages]
    assert "worker.alert.ocr-node-09" in routing_keys
    assert "worker.ack.ocr-node-09" in routing_keys
    warn_payload = next(p for rk, p in alerts.messages if rk == "worker.alert.ocr-node-09")
    assert warn_payload["code"] == WarningCodes.CONFIG_CLAMPED_WARN


def test_processor_append_mode_respects_doc_seq_offset(tmp_path: Path) -> None:
    storage = FakeStorageClient()
    fake_redis = FakeRedis()
    settings = WorkerSettings(NODE_ID="ocr-node-test", NVME_TMP_DIR=tmp_path / "nvme")
    control = ControlPlane(settings, redis_client=fake_redis, verapdf_available=True)
    base_job, ocr_map = _seed_batch(tmp_path, storage)

    append_job = base_job.model_copy(
        update={
            "job_id": "job-append-1",
            "sync_mode": "APPEND",
            "doc_seq_offset": 10,
        }
    )

    processor = BatchJobProcessor(
        settings=settings,
        storage=storage,
        control=control,
        ocr_pipeline=FakeOcrPipeline(ocr_map),  # type: ignore[arg-type]
        splitter=ThreeTierDocumentSplitter(low_confidence_threshold=0.95),
        metadata_extractor=MetadataExtractor(),
        pdfa_builder=AdaptiveMrcPdfaBuilder(),
        pdfa_validator=SequenceValidator([True, True]),
    )

    result = processor.process_job(append_job)

    assert result.status == "COMPLETED"
    assert result.sync_mode == "APPEND"
    assert len(result.documents) == 2
    assert result.documents[0].doc_seq == "0000011"
    assert result.documents[0].document_id == "HS100.0000011"
    assert result.documents[0].pdfa_object_key == "P01/HS100/0000011.pdf"
    assert result.documents[1].doc_seq == "0000012"
    assert result.documents[1].document_id == "HS100.0000012"
    assert ("pdfa-clean", "P01/HS100/0000011.pdf") in storage.objects
    assert ("pdfa-clean", "P01/HS100/0000012.pdf") in storage.objects


def test_processor_replace_doc_only_processes_target_pages_and_preserves_keys(tmp_path: Path) -> None:
    storage = FakeStorageClient()
    fake_redis = FakeRedis()
    settings = WorkerSettings(NODE_ID="ocr-node-test", NVME_TMP_DIR=tmp_path / "nvme")
    control = ControlPlane(settings, redis_client=fake_redis, verapdf_available=True)
    base_job, ocr_map = _seed_batch(tmp_path, storage)

    # Pre-seed an untouched document (#2) to ensure REPLACE_DOC never touches or deletes it
    storage.put_raw("pdfa-clean", "P01/HS100/0000002.pdf", b"existing-doc-2")

    replace_job = base_job.model_copy(
        update={
            "job_id": "job-replace-1",
            "sync_mode": "REPLACE_DOC",
            "replace_targets": [
                ReplaceDocTarget(
                    document_id="HS100.0000001",
                    doc_seq="0000001",
                    page_start=1,
                    page_end=2,
                    pdfa_object_key="P01/HS100/0000001.pdf",
                    ocr_json_key="P01/HS100/0000001.ocr.json",
                )
            ],
        }
    )

    fake_ocr = FakeOcrPipeline(ocr_map)
    processor = BatchJobProcessor(
        settings=settings,
        storage=storage,
        control=control,
        ocr_pipeline=fake_ocr,  # type: ignore[arg-type]
        splitter=ThreeTierDocumentSplitter(low_confidence_threshold=0.95),
        metadata_extractor=MetadataExtractor(),
        pdfa_builder=AdaptiveMrcPdfaBuilder(),
        pdfa_validator=SequenceValidator([True]),
    )

    result = processor.process_job(replace_job)

    assert result.status == "COMPLETED"
    assert result.sync_mode == "REPLACE_DOC"
    # Must ONLY OCR target pages 1 & 2, completely skipping page 3
    assert sorted(fake_ocr.processed_page_nos) == [1, 2]
    assert len(result.documents) == 1
    doc = result.documents[0]
    assert doc.document_id == "HS100.0000001"
    assert doc.doc_seq == "0000001"
    assert doc.page_range == [1, 2]
    assert doc.pdfa_object_key == "P01/HS100/0000001.pdf"
    assert doc.ocr_json_key == "P01/HS100/0000001.ocr.json"
    assert doc.split_confidence == 1.0
    assert doc.low_confidence_flag is False
    assert ("pdfa-clean", "P01/HS100/0000001.pdf") in storage.objects
    assert ("pdfa-clean", "P01/HS100/0000001.ocr.json") in storage.objects
    assert storage.objects[("pdfa-clean", "P01/HS100/0000002.pdf")] == b"existing-doc-2"


def test_processor_smart_sync_replaces_target_and_appends_new_pages_simultaneously(tmp_path: Path) -> None:
    storage = FakeStorageClient()
    fake_redis = FakeRedis()
    settings = WorkerSettings(NODE_ID="ocr-node-test", NVME_TMP_DIR=tmp_path / "nvme")
    control = ControlPlane(settings, redis_client=fake_redis, verapdf_available=True)
    base_job, ocr_map = _seed_batch(tmp_path, storage)

    # Add page 4 as a newly appended page in manifest alongside pages 1..3
    p4_bytes = _make_tiff_bytes(tmp_path, "p4.tif")
    s4 = storage.put_raw("raw-scan", "P01/B100/smart_p4.tif", p4_bytes)
    manifest = storage.get_json("raw-scan", "P01/B100/manifest.json")
    manifest["pages"].append(
        {"page_no": 4, "object_key": "P01/B100/smart_p4.tif", "sha256": s4, "paper_size": "A4"}
    )
    storage.put_raw("raw-scan", "P01/B100/manifest_smart.json", json.dumps(manifest).encode("utf-8"))
    ocr_map[4] = [
        OcrLine(text="UBND QUẬN 1", bbox_norm=[0.06, 0.05, 0.35, 0.08], confidence=0.98),
        OcrLine(text="Số: 77/CV-UBND", bbox_norm=[0.08, 0.14, 0.35, 0.17], confidence=0.97),
        OcrLine(text="CÔNG VĂN", bbox_norm=[0.38, 0.24, 0.62, 0.27], confidence=0.98),
        OcrLine(text="Về việc bổ sung trang mới", bbox_norm=[0.20, 0.29, 0.80, 0.32], confidence=0.96),
    ]

    # Pre-seed untouched Doc #2 (page 3) on pdfa-clean
    storage.put_raw("pdfa-clean", "P01/HS100/0000002.pdf", b"untouched-doc-2")

    smart_job = base_job.model_copy(
        update={
            "job_id": "job-smart-1",
            "manifest_key": "P01/B100/manifest_smart.json",
            "sync_mode": "SMART_SYNC",
            "doc_seq_offset": 2,
            "replace_targets": [
                ReplaceDocTarget(
                    document_id="HS100.0000001",
                    doc_seq="0000001",
                    page_start=1,
                    page_end=2,
                    pdfa_object_key="P01/HS100/0000001.pdf",
                    ocr_json_key="P01/HS100/0000001.ocr.json",
                )
            ],
            "append_pages": [4],
        }
    )

    fake_ocr = FakeOcrPipeline(ocr_map)
    processor = BatchJobProcessor(
        settings=settings,
        storage=storage,
        control=control,
        ocr_pipeline=fake_ocr,  # type: ignore[arg-type]
        splitter=ThreeTierDocumentSplitter(low_confidence_threshold=0.95),
        metadata_extractor=MetadataExtractor(),
        pdfa_builder=AdaptiveMrcPdfaBuilder(),
        pdfa_validator=SequenceValidator([True, True]),
    )

    result = processor.process_job(smart_job)

    assert result.status == "COMPLETED"
    assert result.sync_mode == "SMART_SYNC"
    # Must ONLY OCR pages 1, 2 (target) and 4 (append) — completely skipping untouched page 3!
    assert sorted(fake_ocr.processed_page_nos) == [1, 2, 4]
    assert len(result.documents) == 2

    replaced_doc = result.documents[0]
    assert replaced_doc.document_id == "HS100.0000001"
    assert replaced_doc.doc_seq == "0000001"
    assert replaced_doc.page_range == [1, 2]

    appended_doc = result.documents[1]
    assert appended_doc.document_id == "HS100.0000003"
    assert appended_doc.doc_seq == "0000003"
    assert appended_doc.page_range == [4, 4]
    assert appended_doc.suggested_fields.so_ky_hieu == "77/CV-UBND"

    # Untouched Doc #2 stays 100% intact
    assert storage.objects[("pdfa-clean", "P01/HS100/0000002.pdf")] == b"untouched-doc-2"
    assert ("pdfa-clean", "P01/HS100/0000003.pdf") in storage.objects



