"""Validate MOD-02 Pydantic payloads against contracts/mod02/*.schema.json."""

from __future__ import annotations

import json
from pathlib import Path

from jsonschema import Draft202012Validator
from referencing import Registry, Resource

from mod02_worker.models import (
    BatchManifest,
    DocumentResultSummary,
    FieldBox,
    JobMetrics,
    ManifestPage,
    OcrDocumentDetail,
    OcrJobInbound,
    OcrJobResult,
    OcrLine,
    OcrPageDetail,
    SuggestedFields,
    WorkerCapabilities,
    WorkerConfig,
    WorkerHeartbeat,
    WorkerRuntimeMetrics,
)

CONTRACTS_DIR = Path(__file__).resolve().parents[3] / "contracts" / "mod02"


def _load_validator(schema_filename: str) -> Draft202012Validator:
    resources = []
    for p in CONTRACTS_DIR.glob("*.schema.json"):
        data = json.loads(p.read_text(encoding="utf-8"))
        res = Resource.from_contents(data)
        resources.append((data["$id"], res))
        resources.append((f"./{p.name}", res))
        resources.append((p.name, res))
    registry = Registry().with_resources(resources)
    schema = json.loads((CONTRACTS_DIR / schema_filename).read_text(encoding="utf-8"))
    return Draft202012Validator(schema, registry=registry)


def test_all_contract_schemas_validate_models() -> None:
    sha = "a" * 64

    manifest = BatchManifest(
        batch_id="BATCH-2026-001",
        phong_code="P01",
        hoso_code="HS001",
        idempotency_key="idem-001",
        respect_mod01_boundaries=True,
        pages=[ManifestPage(page_no=1, object_key="P01/BATCH-2026-001/0001.tif", sha256=sha, mod01_doc_seq=1)],
    )
    _load_validator("manifest.schema.json").validate(manifest.model_dump(mode="json"))

    inbound = OcrJobInbound(
        job_id="job-001",
        batch_id="BATCH-2026-001",
        phong_code="P01",
        hoso_code="HS001",
        manifest_key="P01/BATCH-2026-001/manifest.json",
        idempotency_key="idem-001",
        languages=["vi", "en", "fr", "ru"],
    )
    _load_validator("ocr-job-inbound.schema.json").validate(inbound.model_dump(mode="json"))

    inbound_replace = OcrJobInbound(
        job_id="job-002",
        batch_id="BATCH-2026-001",
        phong_code="P01",
        hoso_code="HS001",
        manifest_key="P01/BATCH-2026-001/manifest_replace_20270102.json",
        idempotency_key="idem-001-rdoc",
        sync_mode="REPLACE_DOC",
        doc_seq_offset=0,
        replace_targets=[
            {
                "document_id": "HS001.0000001",
                "doc_seq": "0000001",
                "page_start": 1,
                "page_end": 2,
                "pdfa_object_key": "P01/HS001/0000001.pdf",
                "ocr_json_key": "P01/HS001/0000001.ocr.json",
            }
        ],
    )
    _load_validator("ocr-job-inbound.schema.json").validate(inbound_replace.model_dump(mode="json"))

    inbound_smart = OcrJobInbound(
        job_id="job-003",
        batch_id="BATCH-2026-001",
        phong_code="P01",
        hoso_code="HS001",
        manifest_key="P01/BATCH-2026-001/manifest_smart_20270102.json",
        idempotency_key="idem-001-smart",
        sync_mode="SMART_SYNC",
        doc_seq_offset=5,
        replace_targets=[
            {
                "document_id": "HS001.0000002",
                "doc_seq": "0000002",
                "page_start": 3,
                "page_end": 5,
                "pdfa_object_key": "P01/HS001/0000002.pdf",
                "ocr_json_key": "P01/HS001/0000002.ocr.json",
            }
        ],
        append_pages=[11, 12],
    )
    _load_validator("ocr-job-inbound.schema.json").validate(inbound_smart.model_dump(mode="json"))

    fields = SuggestedFields(
        so_ky_hieu="123/QĐ-UBND",
        co_quan_ban_hanh="ỦY BAN NHÂN DÂN TP.HCM",
        ngay_ban_hanh="30/12/2026",
        trich_yeu="Về việc phê duyệt kế hoạch số hóa tài liệu lưu trữ",
        loai_van_ban="QUYẾT ĐỊNH",
    )

    detail = OcrDocumentDetail(
        job_id="job-001",
        document_id="HS001.0000001",
        doc_seq="0000001",
        page_range=[1, 2],
        split_confidence=0.985,
        low_confidence_flag=False,
        languages_detected=["vi"],
        full_text_utf8="QUYẾT ĐỊNH Số: 123/QĐ-UBND",
        suggested_fields=fields,
        field_boxes=[
            FieldBox(
                field_key="so_ky_hieu",
                page=1,
                bbox_norm=[0.08, 0.15, 0.35, 0.19],
                text="123/QĐ-UBND",
                confidence=0.97,
            )
        ],
        pages=[
            OcrPageDetail(
                page_no=1,
                doc_page_index=1,
                width_px=2480,
                height_px=3508,
                dpi=300,
                language="vi",
                lines=[OcrLine(text="Số: 123/QĐ-UBND", bbox_norm=[0.08, 0.15, 0.35, 0.19], confidence=0.97)],
            )
        ],
    )
    _load_validator("ocr-document-detail.schema.json").validate(detail.model_dump(mode="json"))

    result = OcrJobResult(
        job_id="job-001",
        batch_id="BATCH-2026-001",
        phong_code="P01",
        hoso_code="HS001",
        node_id="ocr-node-01",
        status="COMPLETED",
        documents=[
            DocumentResultSummary(
                document_id="HS001.0000001",
                doc_seq="0000001",
                page_range=[1, 2],
                pdfa_object_key="P01/HS001/0000001.pdf",
                pdfa_sha256=sha,
                ocr_json_key="P01/HS001/0000001.ocr.json",
                ocr_json_sha256=sha,
                pdfa_valid=True,
                avg_page_size_kb=142.5,
                split_confidence=0.985,
                low_confidence_flag=False,
                warnings=[],
                suggested_fields=fields,
            )
        ],
        metrics=JobMetrics(total_pages=2, processed_pages=2, elapsed_ms=1200, pages_per_min=100.0),
    )
    _load_validator("ocr-job-result.schema.json").validate(result.model_dump(mode="json"))

    cfg = WorkerConfig(
        max_processes=8,
        cpu_cores_affinity="0-7",
        queue_prefetch=16,
        schedule_window="07:00-23:00",
        accept_new_jobs=True,
    )
    _load_validator("worker-config.schema.json").validate(cfg.model_dump(mode="json"))

    hb = WorkerHeartbeat(
        node_id="ocr-node-01",
        hostname="ocr-srv-01",
        status="ONLINE",
        capabilities=WorkerCapabilities(
            max_cpu_cores=16,
            cpu_allowed_list=list(range(16)),
            ram_total_gb=64.0,
            ram_safe_limit_gb=54.4,
            nvme_free_gb=500.0,
            recommended_max_processes=13,
            cgroup_v2_detected=True,
        ),
        active_config=cfg,
        runtime_metrics=WorkerRuntimeMetrics(active_jobs=1, pages_per_min=112.4, cpu_percent=42.5, ram_used_gb=12.1),
    )
    _load_validator("worker-heartbeat.schema.json").validate(hb.model_dump(mode="json"))

