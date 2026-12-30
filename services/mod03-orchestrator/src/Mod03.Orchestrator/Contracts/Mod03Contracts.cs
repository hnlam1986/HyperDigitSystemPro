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

