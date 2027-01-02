"""Pydantic v2 models matching contracts/mod02/*.schema.json."""

from __future__ import annotations

from datetime import datetime, timezone
from typing import Literal
from pydantic import BaseModel, Field, field_validator


def utc_now_iso() -> str:
    return datetime.now(timezone.utc).isoformat()


PaperSize = Literal["A4", "A3", "A2", "A1", "A0", "CUSTOM"]
LanguageCode = Literal["vi", "en", "fr", "ru"]
DpiMode = Literal["ADMIN_200", "ADMIN_300", "MAP_300"]
JobStatus = Literal["COMPLETED", "CANCELLED", "FAILED"]
SyncMode = Literal["NEW", "APPEND", "REPLACE_DOC", "REPLACE_BATCH", "SMART_SYNC"]
WorkerStatus = Literal["ONLINE", "DRAIN", "PAUSED_SCHEDULE", "OFFLINE"]
FieldKey = Literal[
    "so_ky_hieu",
    "co_quan_ban_hanh",
    "ngay_ban_hanh",
    "trich_yeu",
    "loai_van_ban",
    "nguoi_ky",
    "chuc_vu_nguoi_ky",
]


class ManifestPage(BaseModel):
    page_no: int = Field(ge=1)
    object_key: str = Field(min_length=1)
    sha256: str = Field(pattern=r"^[a-fA-F0-9]{64}$")
    dpi: int | None = Field(default=None, ge=150)
    paper_size: PaperSize = "A4"
    barcode_separator: bool = False
    barcode_value: str | None = None
    patch_code: str | None = None
    manual_doc_start: bool = False
    mod01_doc_seq: int | None = Field(default=None, ge=1)


class BatchManifest(BaseModel):
    batch_id: str = Field(min_length=1)
    phong_code: str = Field(min_length=1)
    hoso_code: str = Field(min_length=1)
    idempotency_key: str = Field(min_length=1)
    scanner_profile: str = "ADMIN_300DPI"
    dpi: int = Field(default=300, ge=150)
    color_depth: int = Field(default=24, ge=8)
    created_at: str | None = None
    respect_mod01_boundaries: bool = False
    pages: list[ManifestPage] = Field(min_length=1)


class ReplaceDocTarget(BaseModel):
    document_id: str = Field(min_length=1)
    doc_seq: str = Field(min_length=1)
    page_start: int = Field(ge=1)
    page_end: int = Field(ge=1)
    pdfa_object_key: str = Field(min_length=1)
    ocr_json_key: str = Field(min_length=1)


class OcrJobInbound(BaseModel):
    job_id: str = Field(min_length=1)
    batch_id: str = Field(min_length=1)
    phong_code: str = Field(min_length=1)
    hoso_code: str = Field(min_length=1)
    manifest_key: str = Field(min_length=1)
    idempotency_key: str = Field(min_length=1)
    languages: list[LanguageCode] = Field(default_factory=lambda: ["vi", "en"], min_length=1)
    dpi_mode: DpiMode = "ADMIN_300"
    target_max_kb: int = Field(default=200, ge=50)
    node_affinity: str | None = None
    priority: int = Field(default=5, ge=0, le=10)
    callback_url: str | None = None
    correlation_id: str | None = None
    sync_mode: SyncMode = "NEW"
    doc_seq_offset: int = Field(default=0, ge=0)
    replace_targets: list[ReplaceDocTarget] = Field(default_factory=list)
    append_pages: list[int] = Field(default_factory=list)


class SuggestedFields(BaseModel):
    so_ky_hieu: str | None = None
    co_quan_ban_hanh: str | None = None
    ngay_ban_hanh: str | None = None
    trich_yeu: str | None = None
    loai_van_ban: str | None = None
    nguoi_ky: str | None = None
    chuc_vu_nguoi_ky: str | None = None


class FieldBox(BaseModel):
    field_key: FieldKey
    page: int = Field(ge=1)
    bbox_norm: list[float] = Field(min_length=4, max_length=4)
    text: str
    confidence: float = Field(ge=0.0, le=1.0)

    @field_validator("bbox_norm")
    @classmethod
    def _validate_bbox(cls, v: list[float]) -> list[float]:
        x1, y1, x2, y2 = v
        if not (0.0 <= x1 <= 1.0 and 0.0 <= y1 <= 1.0 and 0.0 <= x2 <= 1.0 and 0.0 <= y2 <= 1.0):
            raise ValueError("bbox_norm values must lie within [0.0, 1.0]")
        if x2 < x1 or y2 < y1:
            raise ValueError("bbox_norm must satisfy x1 <= x2 and y1 <= y2")
        return [round(float(c), 6) for c in v]


class OcrLine(BaseModel):
    text: str
    bbox_norm: list[float] = Field(min_length=4, max_length=4)
    confidence: float = Field(ge=0.0, le=1.0)
    language: str = "vi"


class OcrPageDetail(BaseModel):
    page_no: int = Field(ge=1)
    doc_page_index: int = Field(ge=1)
    width_px: int = Field(ge=1)
    height_px: int = Field(ge=1)
    dpi: int = Field(ge=72)
    language: str = "vi"
    lines: list[OcrLine] = Field(default_factory=list)


class OcrDocumentDetail(BaseModel):
    """Detailed OCR JSON stored in RustFS S3 pdfa-clean/{phong}/{hoso}/{doc_seq}.ocr.json."""

    job_id: str
    document_id: str
    doc_seq: str = Field(pattern=r"^[0-9]{7}$")
    page_range: list[int] = Field(min_length=2, max_length=2)
    split_confidence: float = Field(ge=0.0, le=1.0)
    low_confidence_flag: bool = False
    languages_detected: list[str] = Field(default_factory=list)
    full_text_utf8: str
    suggested_fields: SuggestedFields
    field_boxes: list[FieldBox] = Field(default_factory=list)
    pages: list[OcrPageDetail] = Field(default_factory=list)


class DocumentResultSummary(BaseModel):
    document_id: str
    doc_seq: str = Field(pattern=r"^[0-9]{7}$")
    page_range: list[int] = Field(min_length=2, max_length=2)
    pdfa_object_key: str
    pdfa_sha256: str = Field(pattern=r"^[a-f0-9]{64}$")
    ocr_json_key: str
    ocr_json_sha256: str = Field(pattern=r"^[a-f0-9]{64}$")
    pdfa_valid: bool
    avg_page_size_kb: float = Field(ge=0.0)
    split_confidence: float = Field(ge=0.0, le=1.0)
    low_confidence_flag: bool
    warnings: list[str] = Field(default_factory=list)
    suggested_fields: SuggestedFields


class JobMetrics(BaseModel):
    total_pages: int = Field(ge=0)
    processed_pages: int = Field(ge=0)
    elapsed_ms: int = Field(ge=0)
    pages_per_min: float = Field(ge=0.0)


class OcrJobResult(BaseModel):
    """Lightweight event published to RabbitMQ ocr.results & ops.events.topic."""

    job_id: str
    batch_id: str
    phong_code: str
    hoso_code: str
    node_id: str
    status: JobStatus
    sync_mode: SyncMode = "NEW"
    error_code: str | None = None
    error_message: str | None = None
    completed_at: str = Field(default_factory=utc_now_iso)
    documents: list[DocumentResultSummary] = Field(default_factory=list)
    metrics: JobMetrics


class WorkerConfig(BaseModel):
    max_processes: int = Field(ge=1)
    cpu_cores_affinity: str = Field(min_length=1)
    queue_prefetch: int = Field(ge=1)
    schedule_window: str = Field(
        pattern=r"^([01][0-9]|2[0-3]):[0-5][0-9]-([01][0-9]|2[0-3]):[0-5][0-9]$"
    )
    accept_new_jobs: bool = True
    gpu_max_concurrent: int = Field(default=2, ge=0, le=4)
    hybrid_cpu_slots: int = Field(default=2, ge=0, le=2)
    gpu_max_temp_c: int = Field(default=78, ge=60, le=78)
    cpu_ocr_max_percent: int = Field(default=80, ge=30, le=80)
    rec_batch_size: int = Field(default=16, ge=1, le=16)
    config_version: int = Field(default=1, ge=1)
    updated_by: str | None = None
    updated_at: str | None = None


class WorkerCapabilities(BaseModel):
    max_cpu_cores: int = Field(ge=1)
    cpu_allowed_list: list[int] = Field(min_length=1)
    ram_total_gb: float = Field(ge=0.0)
    ram_safe_limit_gb: float = Field(ge=0.0)
    nvme_free_gb: float = Field(ge=0.0)
    recommended_max_processes: int = Field(ge=1)
    cgroup_v2_detected: bool = False
    gpu_available: bool = False
    gpu_name: str | None = None
    gpu_vram_total_mb: int = Field(default=0, ge=0)
    gpu_recommended_max_concurrent: int = Field(default=0, ge=0)


class WorkerRuntimeMetrics(BaseModel):
    active_jobs: int = Field(default=0, ge=0)
    pages_per_min: float = Field(default=0.0, ge=0.0)
    cpu_percent: float = Field(default=0.0, ge=0.0)
    ram_used_gb: float = Field(default=0.0, ge=0.0)
    cpu_temp_c: float | None = None
    gpu_temp_c: int | None = None
    gpu_util_percent: int | None = None
    gpu_vram_used_mb: int | None = None
    verapdf_available: bool = False
    onnx_models_loaded: list[str] = Field(default_factory=list)


class WorkerHeartbeat(BaseModel):
    node_id: str
    hostname: str
    status: WorkerStatus
    timestamp: str = Field(default_factory=utc_now_iso)
    capabilities: WorkerCapabilities
    active_config: WorkerConfig
    runtime_metrics: WorkerRuntimeMetrics

