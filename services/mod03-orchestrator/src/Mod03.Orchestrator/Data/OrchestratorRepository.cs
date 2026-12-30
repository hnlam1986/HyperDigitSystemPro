using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using Mod03.Orchestrator.Configuration;
using Mod03.Orchestrator.Contracts;
using Npgsql;

namespace Mod03.Orchestrator.Data;

public sealed class OcrJobRecord
{
    public string JobId { get; set; } = string.Empty;
    public string BatchId { get; set; } = string.Empty;
    public string PhongCode { get; set; } = string.Empty;
    public string HosoCode { get; set; } = string.Empty;
    public string ManifestKey { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string PriorityTier { get; set; } = "normal";
    public int Priority { get; set; }
    public string Status { get; set; } = "QUEUED";
    public string? NodeId { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public int TotalPages { get; set; }
    public int ProcessedPages { get; set; }
    public long ElapsedMs { get; set; }
    public double PagesPerMin { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
}

public sealed class PipelineStageSummaryRecord
{
    public long QueuedJobs { get; set; }
    public long ProcessingJobs { get; set; }
    public long CompletedJobs { get; set; }
    public long CancelRequestedJobs { get; set; }
    public long CancelledJobs { get; set; }
    public long FailedJobs { get; set; }
    public long TotalPages { get; set; }
    public long ProcessedPages { get; set; }
    public long TotalDocuments { get; set; }
    public long LowConfidenceDocuments { get; set; }
}

public sealed class OrchestratorRepository(IOptions<OrchestratorOptions> options)
{
    private NpgsqlConnection CreateConnection() => new(options.Value.PostgresConnectionString);

    public async Task<OcrJobRecord?> GetByIdempotencyKeyAsync(string idempotencyKey)
    {
        const string sql = """
            SELECT job_id AS JobId, batch_id AS BatchId, phong_code AS PhongCode, hoso_code AS HosoCode,
                   manifest_key AS ManifestKey, idempotency_key AS IdempotencyKey,
                   priority_tier AS PriorityTier, priority AS Priority, status AS Status,
                   node_id AS NodeId, error_code AS ErrorCode, error_message AS ErrorMessage,
                   total_pages AS TotalPages, processed_pages AS ProcessedPages,
                   elapsed_ms AS ElapsedMs, pages_per_min AS PagesPerMin,
                   created_at AS CreatedAt, updated_at AS UpdatedAt, completed_at AS CompletedAt
            FROM ocr_jobs
            WHERE idempotency_key = @IdempotencyKey;
            """;
        await using var conn = CreateConnection();
        return await conn.QuerySingleOrDefaultAsync<OcrJobRecord>(sql, new { IdempotencyKey = idempotencyKey });
    }

    public async Task<OcrJobRecord?> GetByJobIdAsync(string jobId)
    {
        const string sql = """
            SELECT job_id AS JobId, batch_id AS BatchId, phong_code AS PhongCode, hoso_code AS HosoCode,
                   manifest_key AS ManifestKey, idempotency_key AS IdempotencyKey,
                   priority_tier AS PriorityTier, priority AS Priority, status AS Status,
                   node_id AS NodeId, error_code AS ErrorCode, error_message AS ErrorMessage,
                   total_pages AS TotalPages, processed_pages AS ProcessedPages,
                   elapsed_ms AS ElapsedMs, pages_per_min AS PagesPerMin,
                   created_at AS CreatedAt, updated_at AS UpdatedAt, completed_at AS CompletedAt
            FROM ocr_jobs
            WHERE job_id = @JobId;
            """;
        await using var conn = CreateConnection();
        return await conn.QuerySingleOrDefaultAsync<OcrJobRecord>(sql, new { JobId = jobId });
    }

    public async Task<IReadOnlyList<OcrJobRecord>> ListJobsAsync(string? status, int limit = 50)
    {
        limit = Math.Clamp(limit, 1, 200);
        const string sql = """
            SELECT job_id AS JobId, batch_id AS BatchId, phong_code AS PhongCode, hoso_code AS HosoCode,
                   manifest_key AS ManifestKey, idempotency_key AS IdempotencyKey,
                   priority_tier AS PriorityTier, priority AS Priority, status AS Status,
                   node_id AS NodeId, error_code AS ErrorCode, error_message AS ErrorMessage,
                   total_pages AS TotalPages, processed_pages AS ProcessedPages,
                   elapsed_ms AS ElapsedMs, pages_per_min AS PagesPerMin,
                   created_at AS CreatedAt, updated_at AS UpdatedAt, completed_at AS CompletedAt
            FROM ocr_jobs
            WHERE (@Status IS NULL OR status = @Status)
            ORDER BY created_at DESC
            LIMIT @Limit;
            """;
        await using var conn = CreateConnection();
        var rows = await conn.QueryAsync<OcrJobRecord>(sql, new { Status = status, Limit = limit });
        return rows.ToList();
    }

    public async Task InsertQueuedJobAsync(
        OcrJobInboundMessage inbound,
        string priorityTier,
        string actorId,
        string? actorIp)
    {
        var payloadJson = JsonSerializer.Serialize(inbound, Mod03JsonDefaults.Options);
        const string sql = """
            INSERT INTO ocr_jobs (
                job_id, batch_id, phong_code, hoso_code, manifest_key, idempotency_key,
                priority_tier, priority, status, payload_json
            ) VALUES (
                @JobId, @BatchId, @PhongCode, @HosoCode, @ManifestKey, @IdempotencyKey,
                @PriorityTier, @Priority, 'QUEUED', CAST(@PayloadJson AS jsonb)
            );
            """;
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync(sql, new
        {
            inbound.JobId,
            inbound.BatchId,
            inbound.PhongCode,
            inbound.HosoCode,
            inbound.ManifestKey,
            inbound.IdempotencyKey,
            PriorityTier = priorityTier,
            inbound.Priority,
            PayloadJson = payloadJson
        }, tx);

        await InsertAuditInternalAsync(conn, tx, "ocr_job", inbound.JobId, "ENQUEUED", actorId, actorIp, null, payloadJson);
        await tx.CommitAsync();
    }

    public async Task MarkCancelRequestedAsync(string jobId, string reason, string actorId, string? actorIp)
    {
        const string sql = """
            UPDATE ocr_jobs
            SET status = 'CANCEL_REQUESTED',
                error_message = @Reason,
                row_version = row_version + 1,
                updated_at = NOW()
            WHERE job_id = @JobId
              AND status IN ('QUEUED', 'PROCESSING');
            """;
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync(sql, new { JobId = jobId, Reason = reason }, tx);
        await InsertAuditInternalAsync(
            conn, tx, "ocr_job", jobId, "CANCEL_REQUESTED", actorId, actorIp,
            null, JsonSerializer.Serialize(new { reason }));
        await tx.CommitAsync();
    }

    public async Task ApplyJobResultAsync(OcrJobResultEvent result)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        const string updateJobSql = """
            INSERT INTO ocr_jobs (
                job_id, batch_id, phong_code, hoso_code, manifest_key, idempotency_key,
                status, node_id, error_code, error_message,
                total_pages, processed_pages, elapsed_ms, pages_per_min,
                payload_json, completed_at, updated_at
            ) VALUES (
                @JobId, @BatchId, @PhongCode, @HosoCode, '', @JobId,
                @Status, @NodeId, @ErrorCode, @ErrorMessage,
                @TotalPages, @ProcessedPages, @ElapsedMs, @PagesPerMin,
                '{}'::jsonb, @CompletedAt, NOW()
            )
            ON CONFLICT (job_id) DO UPDATE SET
                status = EXCLUDED.status,
                node_id = EXCLUDED.node_id,
                error_code = EXCLUDED.error_code,
                error_message = EXCLUDED.error_message,
                total_pages = EXCLUDED.total_pages,
                processed_pages = EXCLUDED.processed_pages,
                elapsed_ms = EXCLUDED.elapsed_ms,
                pages_per_min = EXCLUDED.pages_per_min,
                completed_at = EXCLUDED.completed_at,
                row_version = ocr_jobs.row_version + 1,
                updated_at = NOW();
            """;

        await conn.ExecuteAsync(updateJobSql, new
        {
            result.JobId,
            result.BatchId,
            result.PhongCode,
            result.HosoCode,
            result.Status,
            result.NodeId,
            result.ErrorCode,
            result.ErrorMessage,
            result.Metrics.TotalPages,
            result.Metrics.ProcessedPages,
            result.Metrics.ElapsedMs,
            result.Metrics.PagesPerMin,
            result.CompletedAt
        }, tx);

        if (string.Equals(result.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase))
        {
            const string upsertDocSql = """
                INSERT INTO ocr_documents (
                    document_id, job_id, batch_id, phong_code, hoso_code, doc_seq,
                    page_start, page_end, pdfa_object_key, pdfa_sha256,
                    ocr_json_key, ocr_json_sha256, pdfa_valid, avg_page_size_kb,
                    split_confidence, low_confidence_flag, warnings_json, suggested_fields
                ) VALUES (
                    @DocumentId, @JobId, @BatchId, @PhongCode, @HosoCode, @DocSeq,
                    @PageStart, @PageEnd, @PdfaObjectKey, @PdfaSha256,
                    @OcrJsonKey, @OcrJsonSha256, @PdfaValid, @AvgPageSizeKb,
                    @SplitConfidence, @LowConfidenceFlag,
                    CAST(@WarningsJson AS jsonb), CAST(@SuggestedFieldsJson AS jsonb)
                )
                ON CONFLICT (document_id) DO UPDATE SET
                    pdfa_object_key = EXCLUDED.pdfa_object_key,
                    pdfa_sha256 = EXCLUDED.pdfa_sha256,
                    ocr_json_key = EXCLUDED.ocr_json_key,
                    ocr_json_sha256 = EXCLUDED.ocr_json_sha256,
                    pdfa_valid = EXCLUDED.pdfa_valid,
                    avg_page_size_kb = EXCLUDED.avg_page_size_kb,
                    split_confidence = EXCLUDED.split_confidence,
                    low_confidence_flag = EXCLUDED.low_confidence_flag,
                    warnings_json = EXCLUDED.warnings_json,
                    suggested_fields = EXCLUDED.suggested_fields,
                    row_version = ocr_documents.row_version + 1,
                    updated_at = NOW();
                """;

            foreach (var doc in result.Documents)
            {
                int pageStart = doc.PageRange.Count > 0 ? doc.PageRange[0] : 1;
                int pageEnd = doc.PageRange.Count > 1 ? doc.PageRange[1] : pageStart;
                await conn.ExecuteAsync(upsertDocSql, new
                {
                    doc.DocumentId,
                    result.JobId,
                    result.BatchId,
                    result.PhongCode,
                    result.HosoCode,
                    doc.DocSeq,
                    PageStart = pageStart,
                    PageEnd = pageEnd,
                    doc.PdfaObjectKey,
                    doc.PdfaSha256,
                    doc.OcrJsonKey,
                    doc.OcrJsonSha256,
                    doc.PdfaValid,
                    doc.AvgPageSizeKb,
                    doc.SplitConfidence,
                    doc.LowConfidenceFlag,
                    WarningsJson = JsonSerializer.Serialize(doc.Warnings),
                    SuggestedFieldsJson = JsonSerializer.Serialize(doc.SuggestedFields, Mod03JsonDefaults.Options)
                }, tx);
            }
        }

        await InsertAuditInternalAsync(
            conn, tx, "ocr_job", result.JobId, $"RESULT_{result.Status}", result.NodeId, null,
            null, JsonSerializer.Serialize(new { result.Status, result.ErrorCode, docs = result.Documents.Count }));
        await tx.CommitAsync();
    }

    public async Task<int> SaveWorkerConfigAsync(
        string nodeId,
        WorkerConfigDto config,
        WorkerCapabilitiesDto? capabilities,
        string actorId,
        string? actorIp)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var existingJson = await conn.QuerySingleOrDefaultAsync<string>(
            "SELECT config_json::text FROM worker_configs WHERE node_id = @NodeId;",
            new { NodeId = nodeId }, tx);

        var nextVersion = await conn.QuerySingleAsync<int>(
            """
            INSERT INTO worker_configs (node_id, config_json, capabilities_json, config_version, apply_status, updated_by, updated_at)
            VALUES (@NodeId, CAST(@ConfigJson AS jsonb), CAST(@CapabilitiesJson AS jsonb), 1, 'PENDING_APPLY', @ActorId, NOW())
            ON CONFLICT (node_id) DO UPDATE SET
                config_json = EXCLUDED.config_json,
                capabilities_json = COALESCE(EXCLUDED.capabilities_json, worker_configs.capabilities_json),
                config_version = worker_configs.config_version + 1,
                apply_status = 'PENDING_APPLY',
                updated_by = EXCLUDED.updated_by,
                updated_at = NOW()
            RETURNING config_version;
            """,
            new
            {
                NodeId = nodeId,
                ConfigJson = JsonSerializer.Serialize(config, Mod03JsonDefaults.Options),
                CapabilitiesJson = capabilities is null ? null : JsonSerializer.Serialize(capabilities, Mod03JsonDefaults.Options),
                ActorId = actorId
            }, tx);

        await InsertAuditInternalAsync(
            conn, tx, "worker_config", nodeId, "CONFIG_UPDATED", actorId, actorIp,
            existingJson, JsonSerializer.Serialize(config, Mod03JsonDefaults.Options));
        await tx.CommitAsync();
        return nextVersion;
    }

    public async Task UpdateWorkerApplyStatusAsync(string nodeId, string applyStatus)
    {
        await using var conn = CreateConnection();
        await conn.ExecuteAsync(
            "UPDATE worker_configs SET apply_status = @ApplyStatus, updated_at = NOW() WHERE node_id = @NodeId;",
            new { NodeId = nodeId, ApplyStatus = applyStatus });
    }

    public async Task RecordAuditAsync(
        string entityType,
        string entityId,
        string action,
        string actorId,
        string? actorIp,
        object? newValues)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await InsertAuditInternalAsync(
            conn, null, entityType, entityId, action, actorId, actorIp,
            null, newValues is null ? null : JsonSerializer.Serialize(newValues));
    }

    public async Task<PipelineStageSummaryRecord> GetPipelineSummaryAsync()
    {
        const string sql = """
            SELECT queued_jobs AS QueuedJobs,
                   processing_jobs AS ProcessingJobs,
                   completed_jobs AS CompletedJobs,
                   cancel_requested_jobs AS CancelRequestedJobs,
                   cancelled_jobs AS CancelledJobs,
                   failed_jobs AS FailedJobs,
                   total_pages AS TotalPages,
                   processed_pages AS ProcessedPages,
                   total_documents AS TotalDocuments,
                   low_confidence_documents AS LowConfidenceDocuments
            FROM v_ops_pipeline_stage_summary;
            """;
        await using var conn = CreateConnection();
        return await conn.QuerySingleAsync<PipelineStageSummaryRecord>(sql);
    }

    private static Task InsertAuditInternalAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        string entityType,
        string entityId,
        string action,
        string actorId,
        string? actorIp,
        string? oldValuesJson,
        string? newValuesJson)
    {
        const string sql = """
            INSERT INTO audit_logs (entity_type, entity_id, action, actor_id, actor_ip, old_values, new_values)
            VALUES (@EntityType, @EntityId, @Action, @ActorId, @ActorIp,
                    CAST(@OldValues AS jsonb), CAST(@NewValues AS jsonb));
            """;
        return conn.ExecuteAsync(sql, new
        {
            EntityType = entityType,
            EntityId = entityId,
            Action = action,
            ActorId = string.IsNullOrWhiteSpace(actorId) ? "system" : actorId,
            ActorIp = actorIp,
            OldValues = oldValuesJson,
            NewValues = newValuesJson
        }, tx);
    }
}

