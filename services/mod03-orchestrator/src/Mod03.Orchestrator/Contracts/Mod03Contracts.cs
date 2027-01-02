using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mod03.Orchestrator.Contracts;

/// <summary>
/// Inbound REST request from MOD-01 (Hyper Scanning Pro / Sync Adapter) to enqueue an OCR batch job.
/// </summary>
public sealed class EnqueueJobRequest
{
    [JsonPropertyName("batch_id")]
    public required string BatchId { get; init; }

    [JsonPropertyName("phong_code")]
    public required string PhongCode { get; init; }

    [JsonPropertyName("hoso_code")]
    public required string HosoCode { get; init; }

    [JsonPropertyName("manifest_key")]
    public required string ManifestKey { get; init; }

    [JsonPropertyName("idempotency_key")]
    public required string IdempotencyKey { get; init; }

    [JsonPropertyName("languages")]
    public List<string>? Languages { get; init; }

    [JsonPropertyName("dpi_mode")]
    public string? DpiMode { get; init; }

    [JsonPropertyName("target_max_kb")]
    public int? TargetMaxKb { get; init; }

    [JsonPropertyName("node_affinity")]
    public string? NodeAffinity { get; init; }

    /// <summary>high, normal (default), or low.</summary>
    [JsonPropertyName("priority_tier")]
    public string? PriorityTier { get; init; }

    /// <summary>0..10 AMQP message priority (default 5).</summary>
    [JsonPropertyName("priority")]
    public int? Priority { get; init; }

    [JsonPropertyName("callback_url")]
    public string? CallbackUrl { get; init; }

    [JsonPropertyName("correlation_id")]
    public string? CorrelationId { get; init; }

    /// <summary>NEW (default) | APPEND | REPLACE_DOC | REPLACE_BATCH | SMART_SYNC</summary>
    [JsonPropertyName("sync_mode")]
    public string? SyncMode { get; init; }

    /// <summary>Target document IDs to re-OCR in-place when sync_mode == REPLACE_DOC.</summary>
    [JsonPropertyName("replace_document_ids")]
    public List<string>? ReplaceDocumentIds { get; init; }

    /// <summary>Modified documents with their NEW page ranges (SMART_SYNC).</summary>
    [JsonPropertyName("smart_replace_docs")]
    public List<SmartDocPageRangeDto>? SmartReplaceDocs { get; init; }

    /// <summary>Newly added page numbers in manifest to OCR &amp; 3-tier split (SMART_SYNC).</summary>
    [JsonPropertyName("append_pages")]
    public List<int>? AppendPages { get; init; }

    /// <summary>Unchanged documents whose page_start..page_end shifted due to earlier inserts/deletes (SMART_SYNC).</summary>
    [JsonPropertyName("shifted_docs")]
    public List<SmartDocPageRangeDto>? ShiftedDocs { get; init; }

    /// <summary>Document IDs whose entire pages were removed from the batch (SMART_SYNC).</summary>
    [JsonPropertyName("deleted_document_ids")]
    public List<string>? DeletedDocumentIds { get; init; }
}

public sealed class SmartDocPageRangeDto
{
    [JsonPropertyName("document_id")]
    public required string DocumentId { get; init; }

    [JsonPropertyName("page_start")]
    public int PageStart { get; init; }

    [JsonPropertyName("page_end")]
    public int PageEnd { get; init; }

    [JsonPropertyName("new_seq_no")]
    public int? NewSeqNo { get; init; }
}

public sealed class ReplaceDocTargetDto
{
    [JsonPropertyName("document_id")]
    public required string DocumentId { get; init; }

    [JsonPropertyName("doc_seq")]
    public required string DocSeq { get; init; }

    [JsonPropertyName("page_start")]
    public int PageStart { get; init; }

    [JsonPropertyName("page_end")]
    public int PageEnd { get; init; }

    [JsonPropertyName("pdfa_object_key")]
    public required string PdfaObjectKey { get; init; }

    [JsonPropertyName("ocr_json_key")]
    public required string OcrJsonKey { get; init; }
}

public sealed class BatchSyncDocInfo
{
    [JsonPropertyName("document_id")]
    public string DocumentId { get; set; } = string.Empty;

    [JsonPropertyName("doc_seq")]
    public string DocSeq { get; set; } = string.Empty;

    [JsonPropertyName("seq_no")]
    public int SeqNo { get; set; }

    [JsonPropertyName("page_start")]
    public int PageStart { get; set; }

    [JsonPropertyName("page_end")]
    public int PageEnd { get; set; }

    [JsonPropertyName("pdfa_object_key")]
    public string PdfaObjectKey { get; set; } = string.Empty;

    [JsonPropertyName("ocr_json_key")]
    public string OcrJsonKey { get; set; } = string.Empty;

    [JsonPropertyName("workflow_state")]
    public string WorkflowState { get; set; } = "READY_FOR_INDEXING";
}

public sealed class BatchSyncCheckResponse
{
    [JsonPropertyName("exists_on_server")]
    public bool ExistsOnServer { get; set; }

    [JsonPropertyName("batch_id")]
    public string? BatchId { get; set; }

    [JsonPropertyName("hoso_code")]
    public string? HosoCode { get; set; }

    [JsonPropertyName("latest_job_id")]
    public string? LatestJobId { get; set; }

    [JsonPropertyName("latest_status")]
    public string? LatestStatus { get; set; }

    [JsonPropertyName("latest_manifest_key")]
    public string? LatestManifestKey { get; set; }

    [JsonPropertyName("latest_idempotency_key")]
    public string? LatestIdempotencyKey { get; set; }

    [JsonPropertyName("total_pages")]
    public int TotalPages { get; set; }

    [JsonPropertyName("max_page_no")]
    public int MaxPageNo { get; set; }

    [JsonPropertyName("max_seq_no")]
    public int MaxSeqNo { get; set; }

    [JsonPropertyName("total_docs")]
    public int TotalDocs { get; set; }

    [JsonPropertyName("indexed_docs")]
    public int IndexedDocs { get; set; }

    [JsonPropertyName("pending_qc_docs")]
    public int PendingQcDocs { get; set; }

    [JsonPropertyName("approved_qc_docs")]
    public int ApprovedQcDocs { get; set; }

    [JsonPropertyName("signed_docs")]
    public int SignedDocs { get; set; }

    [JsonPropertyName("packaged_docs")]
    public int PackagedDocs { get; set; }

    [JsonPropertyName("can_sync_new")]
    public bool CanSyncNew { get; set; }

    [JsonPropertyName("can_append")]
    public bool CanAppend { get; set; }

    [JsonPropertyName("can_replace_doc")]
    public bool CanReplaceDoc { get; set; }

    [JsonPropertyName("can_replace_batch")]
    public bool CanReplaceBatch { get; set; }

    [JsonPropertyName("blocked_reason")]
    public string? BlockedReason { get; set; }

    [JsonPropertyName("documents")]
    public List<BatchSyncDocInfo> Documents { get; set; } = [];
}

/// <summary>
/// Exact wire payload matching contracts/mod02/ocr-job-inbound.schema.json.
/// </summary>
public sealed class OcrJobInboundMessage
{
    [JsonPropertyName("job_id")]
    public required string JobId { get; init; }

    [JsonPropertyName("batch_id")]
    public required string BatchId { get; init; }

    [JsonPropertyName("phong_code")]
    public required string PhongCode { get; init; }

    [JsonPropertyName("hoso_code")]
    public required string HosoCode { get; init; }

    [JsonPropertyName("manifest_key")]
    public required string ManifestKey { get; init; }

    [JsonPropertyName("idempotency_key")]
    public required string IdempotencyKey { get; init; }

    [JsonPropertyName("languages")]
    public List<string> Languages { get; init; } = ["vi", "en"];

    [JsonPropertyName("dpi_mode")]
    public string DpiMode { get; init; } = "ADMIN_300";

    [JsonPropertyName("target_max_kb")]
    public int TargetMaxKb { get; init; } = 200;

    [JsonPropertyName("node_affinity")]
    public string? NodeAffinity { get; init; }

    [JsonPropertyName("priority")]
    public int Priority { get; init; } = 5;

    [JsonPropertyName("callback_url")]
    public string? CallbackUrl { get; init; }

    [JsonPropertyName("correlation_id")]
    public string? CorrelationId { get; init; }

    [JsonPropertyName("sync_mode")]
    public string SyncMode { get; init; } = "NEW";

    [JsonPropertyName("doc_seq_offset")]
    public int DocSeqOffset { get; init; }

    [JsonPropertyName("replace_targets")]
    public List<ReplaceDocTargetDto> ReplaceTargets { get; init; } = [];

    [JsonPropertyName("append_pages")]
    public List<int> AppendPages { get; init; } = [];
}

/// <summary>
/// Exact wire payload matching contracts/mod02/ocr-job-result.schema.json.
/// </summary>
public sealed class OcrJobResultEvent
{
    [JsonPropertyName("job_id")]
    public required string JobId { get; init; }

    [JsonPropertyName("batch_id")]
    public required string BatchId { get; init; }

    [JsonPropertyName("phong_code")]
    public required string PhongCode { get; init; }

    [JsonPropertyName("hoso_code")]
    public required string HosoCode { get; init; }

    [JsonPropertyName("node_id")]
    public required string NodeId { get; init; }

    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("sync_mode")]
    public string? SyncMode { get; init; }

    [JsonPropertyName("stage")]
    public string? Stage { get; init; }

    [JsonPropertyName("stage_done")]
    public int? StageDone { get; init; }

    [JsonPropertyName("stage_total")]
    public int? StageTotal { get; init; }

    [JsonPropertyName("stage_unit")]
    public string? StageUnit { get; init; }

    [JsonPropertyName("error_code")]
    public string? ErrorCode { get; init; }

    [JsonPropertyName("error_message")]
    public string? ErrorMessage { get; init; }

    [JsonPropertyName("completed_at")]
    public DateTimeOffset CompletedAt { get; init; }

    [JsonPropertyName("documents")]
    public List<OcrDocumentResultItem> Documents { get; init; } = [];

    [JsonPropertyName("metrics")]
    public OcrJobMetrics Metrics { get; init; } = new();
}

public sealed class OcrDocumentResultItem
{
    [JsonPropertyName("document_id")]
    public required string DocumentId { get; init; }

    [JsonPropertyName("doc_seq")]
    public required string DocSeq { get; init; }

    [JsonPropertyName("page_range")]
    public List<int> PageRange { get; init; } = [];

    [JsonPropertyName("pdfa_object_key")]
    public required string PdfaObjectKey { get; init; }

    [JsonPropertyName("pdfa_sha256")]
    public required string PdfaSha256 { get; init; }

    [JsonPropertyName("ocr_json_key")]
    public required string OcrJsonKey { get; init; }

    [JsonPropertyName("ocr_json_sha256")]
    public required string OcrJsonSha256 { get; init; }

    [JsonPropertyName("pdfa_valid")]
    public bool PdfaValid { get; init; }

    [JsonPropertyName("avg_page_size_kb")]
    public double AvgPageSizeKb { get; init; }

    [JsonPropertyName("split_confidence")]
    public double SplitConfidence { get; init; }

    [JsonPropertyName("low_confidence_flag")]
    public bool LowConfidenceFlag { get; init; }

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; init; } = [];

    [JsonPropertyName("suggested_fields")]
    public SuggestedFieldsDto SuggestedFields { get; init; } = new();
}

public sealed class SuggestedFieldsDto
{
    [JsonPropertyName("so_ky_hieu")]
    public string? SoKyHieu { get; init; }

    [JsonPropertyName("co_quan_ban_hanh")]
    public string? CoQuanBanHanh { get; init; }

    [JsonPropertyName("ngay_ban_hanh")]
    public string? NgayBanHanh { get; init; }

    [JsonPropertyName("trich_yeu")]
    public string? TrichYeu { get; init; }

    [JsonPropertyName("loai_van_ban")]
    public string? LoaiVanBan { get; init; }

    [JsonPropertyName("nguoi_ky")]
    public string? NguoiKy { get; init; }

    [JsonPropertyName("chuc_vu_nguoi_ky")]
    public string? ChucVuNguoiKy { get; init; }
}

public sealed class OcrJobMetrics
{
    [JsonPropertyName("total_pages")]
    public int TotalPages { get; init; }

    [JsonPropertyName("processed_pages")]
    public int ProcessedPages { get; init; }

    [JsonPropertyName("elapsed_ms")]
    public long ElapsedMs { get; init; }

    [JsonPropertyName("pages_per_min")]
    public double PagesPerMin { get; init; }
}

/// <summary>
/// Exact wire payload matching contracts/mod02/worker-config.schema.json.
/// </summary>
public sealed class WorkerConfigDto
{
    [JsonPropertyName("max_processes")]
    public int MaxProcesses { get; init; }

    [JsonPropertyName("cpu_cores_affinity")]
    public required string CpuCoresAffinity { get; init; }

    [JsonPropertyName("queue_prefetch")]
    public int QueuePrefetch { get; init; }

    [JsonPropertyName("schedule_window")]
    public required string ScheduleWindow { get; init; }

    [JsonPropertyName("accept_new_jobs")]
    public bool AcceptNewJobs { get; init; } = true;

    [JsonPropertyName("gpu_max_concurrent")]
    public int GpuMaxConcurrent { get; init; } = 2;

    [JsonPropertyName("hybrid_cpu_slots")]
    public int HybridCpuSlots { get; init; } = 2;

    [JsonPropertyName("gpu_max_temp_c")]
    public int GpuMaxTempC { get; init; } = 78;

    [JsonPropertyName("cpu_ocr_max_percent")]
    public int CpuOcrMaxPercent { get; init; } = 80;

    [JsonPropertyName("rec_batch_size")]
    public int RecBatchSize { get; init; } = 16;

    [JsonPropertyName("config_version")]
    public int ConfigVersion { get; init; } = 1;

    [JsonPropertyName("updated_by")]
    public string? UpdatedBy { get; init; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; init; }
}

/// <summary>
/// Exact wire payload matching contracts/mod02/worker-heartbeat.schema.json.
/// </summary>
public sealed class WorkerHeartbeatDto
{
    [JsonPropertyName("node_id")]
    public required string NodeId { get; init; }

    [JsonPropertyName("hostname")]
    public string? Hostname { get; init; }

    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("timestamp")]
    public DateTimeOffset Timestamp { get; init; }

    [JsonPropertyName("capabilities")]
    public required WorkerCapabilitiesDto Capabilities { get; init; }

    [JsonPropertyName("active_config")]
    public required WorkerConfigDto ActiveConfig { get; init; }

    [JsonPropertyName("runtime_metrics")]
    public required WorkerRuntimeMetricsDto RuntimeMetrics { get; init; }
}

public sealed class WorkerCapabilitiesDto
{
    [JsonPropertyName("max_cpu_cores")]
    public int MaxCpuCores { get; init; }

    [JsonPropertyName("cpu_allowed_list")]
    public List<int> CpuAllowedList { get; init; } = [];

    [JsonPropertyName("ram_total_gb")]
    public double RamTotalGb { get; init; }

    [JsonPropertyName("ram_safe_limit_gb")]
    public double RamSafeLimitGb { get; init; }

    [JsonPropertyName("nvme_free_gb")]
    public double NvmeFreeGb { get; init; }

    [JsonPropertyName("recommended_max_processes")]
    public int RecommendedMaxProcesses { get; init; }

    [JsonPropertyName("cgroup_v2_detected")]
    public bool CgroupV2Detected { get; init; }

    [JsonPropertyName("gpu_available")]
    public bool GpuAvailable { get; init; }

    [JsonPropertyName("gpu_name")]
    public string? GpuName { get; init; }

    [JsonPropertyName("gpu_vram_total_mb")]
    public int GpuVramTotalMb { get; init; }

    [JsonPropertyName("gpu_recommended_max_concurrent")]
    public int GpuRecommendedMaxConcurrent { get; init; }
}

public sealed class WorkerRuntimeMetricsDto
{
    [JsonPropertyName("active_jobs")]
    public int ActiveJobs { get; init; }

    [JsonPropertyName("pages_per_min")]
    public double PagesPerMin { get; init; }

    [JsonPropertyName("cpu_percent")]
    public double CpuPercent { get; init; }

    [JsonPropertyName("ram_used_gb")]
    public double RamUsedGb { get; init; }

    [JsonPropertyName("cpu_temp_c")]
    public double? CpuTempC { get; init; }

    [JsonPropertyName("gpu_temp_c")]
    public int? GpuTempC { get; init; }

    [JsonPropertyName("gpu_util_percent")]
    public int? GpuUtilPercent { get; init; }

    [JsonPropertyName("gpu_vram_used_mb")]
    public int? GpuVramUsedMb { get; init; }

    [JsonPropertyName("verapdf_available")]
    public bool VerapdfAvailable { get; init; }

    [JsonPropertyName("onnx_models_loaded")]
    public List<string> OnnxModelsLoaded { get; init; } = [];
}

public sealed class CancelJobRequest
{
    [JsonPropertyName("reason")]
    public string? Reason { get; init; }

    [JsonPropertyName("actor_id")]
    public string? ActorId { get; init; }
}

public sealed class RetryDlqRequest
{
    [JsonPropertyName("max_messages")]
    public int MaxMessages { get; init; } = 10;

    [JsonPropertyName("target_priority_tier")]
    public string TargetPriorityTier { get; init; } = "normal";

    [JsonPropertyName("actor_id")]
    public string? ActorId { get; init; }
}

public sealed class DlqMessagePreview
{
    [JsonPropertyName("job_id")]
    public string? JobId { get; init; }

    [JsonPropertyName("batch_id")]
    public string? BatchId { get; init; }

    [JsonPropertyName("error_code")]
    public string? ErrorCode { get; init; }

    [JsonPropertyName("error_message")]
    public string? ErrorMessage { get; init; }

    [JsonPropertyName("failed_node_id")]
    public string? FailedNodeId { get; init; }

    [JsonPropertyName("raw_payload")]
    public JsonElement RawPayload { get; init; }
}

public sealed class QueueDepthSummary
{
    [JsonPropertyName("high")]
    public uint High { get; init; }

    [JsonPropertyName("normal")]
    public uint Normal { get; init; }

    [JsonPropertyName("low")]
    public uint Low { get; init; }

    [JsonPropertyName("dlq")]
    public uint Dlq { get; init; }

    [JsonPropertyName("results")]
    public uint Results { get; init; }
}

public static class Mod03JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = null,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = false
    };
}

