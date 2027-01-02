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
    public string? CurrentStage { get; set; }
    public int StageDone { get; set; }
    public int StageTotal { get; set; }
    public string? StageUnit { get; set; }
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
                   current_stage AS CurrentStage,
                   stage_done AS StageDone, stage_total AS StageTotal, stage_unit AS StageUnit,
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
                   current_stage AS CurrentStage,
                   stage_done AS StageDone, stage_total AS StageTotal, stage_unit AS StageUnit,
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
                   current_stage AS CurrentStage,
                   stage_done AS StageDone, stage_total AS StageTotal, stage_unit AS StageUnit,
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
                priority_tier, priority, status, sync_mode, payload_json
            ) VALUES (
                @JobId, @BatchId, @PhongCode, @HosoCode, @ManifestKey, @IdempotencyKey,
                @PriorityTier, @Priority, 'QUEUED', @SyncMode, CAST(@PayloadJson AS jsonb)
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
            SyncMode = string.IsNullOrWhiteSpace(inbound.SyncMode) ? "NEW" : inbound.SyncMode,
            PayloadJson = payloadJson
        }, tx);

        await InsertAuditInternalAsync(conn, tx, "ocr_job", inbound.JobId, "ENQUEUED", actorId, actorIp, null, payloadJson);
        await tx.CommitAsync();
    }

    public async Task<BatchSyncCheckResponse> GetBatchSyncCheckAsync(string? batchId, string? hosoCode)
    {
        await using var conn = CreateConnection();
        const string jobSql = """
            SELECT job_id AS JobId, batch_id AS BatchId, phong_code AS PhongCode, hoso_code AS HosoCode,
                   manifest_key AS ManifestKey, idempotency_key AS IdempotencyKey,
                   status AS Status, total_pages AS TotalPages
            FROM ocr_jobs
            WHERE status <> 'SUPERSEDED'
              AND (
                    (@BatchId IS NOT NULL AND batch_id = @BatchId)
                    OR (@HosoCode IS NOT NULL AND hoso_code = @HosoCode)
                  )
            ORDER BY
                CASE WHEN @BatchId IS NOT NULL AND batch_id = @BatchId THEN 0 ELSE 1 END,
                created_at DESC
            LIMIT 1;
            """;

        var latestJob = await conn.QuerySingleOrDefaultAsync<OcrJobRecord>(jobSql, new
        {
            BatchId = string.IsNullOrWhiteSpace(batchId) ? null : batchId.Trim(),
            HosoCode = string.IsNullOrWhiteSpace(hosoCode) ? null : hosoCode.Trim()
        });

        var effectiveHoso = !string.IsNullOrWhiteSpace(hosoCode) ? hosoCode.Trim() : latestJob?.HosoCode;
        var docs = new List<BatchSyncDocInfo>();

        if (!string.IsNullOrWhiteSpace(effectiveHoso))
        {
            // Prefer tt05_van_bans if hydrated (contains live workflow_state), otherwise fall back to ocr_documents
            var hasTt05 = await conn.ExecuteScalarAsync<bool>(
                "SELECT to_regclass('public.tt05_van_bans') IS NOT NULL;");

            if (hasTt05)
            {
                const string tt05Sql = """
                    SELECT
                        COALESCE(v.document_id, o.document_id) AS DocumentId,
                        COALESCE(o.doc_seq, LPAD(v.seq_no::text, 7, '0')) AS DocSeq,
                        COALESCE(v.seq_no, NULLIF(regexp_replace(o.doc_seq, '[^0-9]', '', 'g'), '')::int, 1) AS SeqNo,
                        COALESCE(v.page_start, o.page_start) AS PageStart,
                        COALESCE(v.page_end, o.page_end) AS PageEnd,
                        COALESCE(v.pdfa_object_key, o.pdfa_object_key) AS PdfaObjectKey,
                        COALESCE(v.ocr_json_key, o.ocr_json_key) AS OcrJsonKey,
                        COALESCE(v.workflow_state, o.workflow_state) AS WorkflowState
                    FROM ocr_documents o
                    FULL OUTER JOIN tt05_van_bans v ON v.document_id = o.document_id
                    WHERE COALESCE(v.hoso_code, o.hoso_code) = @HosoCode
                    ORDER BY SeqNo ASC, DocumentId ASC;
                    """;
                docs = (await conn.QueryAsync<BatchSyncDocInfo>(tt05Sql, new { HosoCode = effectiveHoso })).ToList();
            }
            else
            {
                const string ocrOnlySql = """
                    SELECT
                        document_id AS DocumentId,
                        doc_seq AS DocSeq,
                        COALESCE(NULLIF(regexp_replace(doc_seq, '[^0-9]', '', 'g'), '')::int, 1) AS SeqNo,
                        page_start AS PageStart,
                        page_end AS PageEnd,
                        pdfa_object_key AS PdfaObjectKey,
                        ocr_json_key AS OcrJsonKey,
                        workflow_state AS WorkflowState
                    FROM ocr_documents
                    WHERE hoso_code = @HosoCode
                    ORDER BY SeqNo ASC, document_id ASC;
                    """;
                docs = (await conn.QueryAsync<BatchSyncDocInfo>(ocrOnlySql, new { HosoCode = effectiveHoso })).ToList();
            }
        }

        int totalDocs = docs.Count;
        int indexedDocs = docs.Count(d => d.WorkflowState is "IN_PROGRESS" or "PENDING_QC" or "REJECTED_FIELD_LEVEL" or "APPROVED_QC" or "SIGNED" or "PACKAGED");
        int pendingQc = docs.Count(d => d.WorkflowState == "PENDING_QC");
        int approvedQc = docs.Count(d => d.WorkflowState == "APPROVED_QC");
        int signedDocs = docs.Count(d => d.WorkflowState == "SIGNED");
        int packagedDocs = docs.Count(d => d.WorkflowState == "PACKAGED");
        int maxPageNo = docs.Count > 0 ? docs.Max(d => d.PageEnd) : (latestJob?.TotalPages ?? 0);
        int maxSeqNo = docs.Count > 0 ? docs.Max(d => d.SeqNo) : 0;

        bool isInProgress = latestJob?.Status is "QUEUED" or "PROCESSING" or "CANCEL_REQUESTED";
        bool isFreshOrReset = latestJob is null || latestJob.Status is "RESET" or "FAILED" or "CANCELLED";
        bool hasLockedSigned = signedDocs > 0 || packagedDocs > 0;

        string? blockedReason = null;
        if (isInProgress)
        {
            blockedReason = $"Batch '{latestJob!.BatchId}' đang ở trạng thái {latestJob.Status} (Job {latestJob.JobId}). Vui lòng chờ OCR hoàn tất hoặc hủy job trước khi đồng bộ lại.";
        }

        return new BatchSyncCheckResponse
        {
            ExistsOnServer = latestJob is not null || totalDocs > 0,
            BatchId = latestJob?.BatchId ?? batchId,
            HosoCode = effectiveHoso,
            LatestJobId = latestJob?.JobId,
            LatestStatus = latestJob?.Status,
            LatestManifestKey = latestJob?.ManifestKey,
            LatestIdempotencyKey = latestJob?.IdempotencyKey,
            TotalPages = Math.Max(latestJob?.TotalPages ?? 0, maxPageNo),
            MaxPageNo = maxPageNo,
            MaxSeqNo = maxSeqNo,
            TotalDocs = totalDocs,
            IndexedDocs = indexedDocs,
            PendingQcDocs = pendingQc,
            ApprovedQcDocs = approvedQc,
            SignedDocs = signedDocs,
            PackagedDocs = packagedDocs,
            CanSyncNew = !isInProgress && (isFreshOrReset && totalDocs == 0),
            CanAppend = !isInProgress && totalDocs > 0,
            CanReplaceDoc = !isInProgress && totalDocs > 0,
            CanReplaceBatch = !isInProgress && !hasLockedSigned,
            BlockedReason = blockedReason,
            Documents = docs
        };
    }

    public async Task<int> GetMaxDocSeqAsync(string hosoCode)
    {
        await using var conn = CreateConnection();
        var maxOcr = await conn.ExecuteScalarAsync<int?>(
            "SELECT MAX(NULLIF(regexp_replace(doc_seq, '[^0-9]', '', 'g'), '')::int) FROM ocr_documents WHERE hoso_code = @HosoCode;",
            new { HosoCode = hosoCode }) ?? 0;

        var hasTt05 = await conn.ExecuteScalarAsync<bool>("SELECT to_regclass('public.tt05_van_bans') IS NOT NULL;");
        int maxTt05 = 0;
        if (hasTt05)
        {
            maxTt05 = await conn.ExecuteScalarAsync<int?>(
                "SELECT MAX(seq_no) FROM tt05_van_bans WHERE hoso_code = @HosoCode;",
                new { HosoCode = hosoCode }) ?? 0;
        }
        return Math.Max(maxOcr, maxTt05);
    }

    public async Task<(List<ReplaceDocTargetDto> Targets, string? Error)> ResolveReplaceTargetsAsync(
        string hosoCode,
        IReadOnlyList<string> documentIds)
    {
        var check = await GetBatchSyncCheckAsync(null, hosoCode);
        var byId = check.Documents.ToDictionary(d => d.DocumentId, StringComparer.OrdinalIgnoreCase);
        var targets = new List<ReplaceDocTargetDto>();

        foreach (var id in documentIds.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!byId.TryGetValue(id.Trim(), out var doc))
            {
                return ([], $"Không tìm thấy văn bản '{id}' trong hồ sơ '{hosoCode}' để chạy REPLACE_DOC.");
            }
            if (doc.WorkflowState is "SIGNED" or "PACKAGED")
            {
                return ([], $"Văn bản '{doc.DocumentId}' đã ở trạng thái {doc.WorkflowState} (đã khóa ký số/đóng gói), không thể ghi đè ảnh rescan.");
            }
            targets.Add(new ReplaceDocTargetDto
            {
                DocumentId = doc.DocumentId,
                DocSeq = doc.DocSeq,
                PageStart = doc.PageStart,
                PageEnd = doc.PageEnd,
                PdfaObjectKey = doc.PdfaObjectKey,
                OcrJsonKey = doc.OcrJsonKey
            });
        }

        if (targets.Count == 0)
        {
            return ([], "Danh sách replace_document_ids trống.");
        }

        return (targets, null);
    }

    public async Task<(List<ReplaceDocTargetDto> Targets, int ShiftedCount, int DeletedCount, string? Error)> PrepareSmartSyncAsync(
        string batchId,
        string hosoCode,
        IReadOnlyList<SmartDocPageRangeDto>? smartReplaceDocs,
        IReadOnlyList<SmartDocPageRangeDto>? shiftedDocs,
        IReadOnlyList<string>? deletedDocumentIds,
        string actorId,
        string? actorIp)
    {
        var check = await GetBatchSyncCheckAsync(batchId, hosoCode);
        if (!string.IsNullOrWhiteSpace(check.BlockedReason))
        {
            return ([], 0, 0, check.BlockedReason);
        }

        var byId = check.Documents.ToDictionary(d => d.DocumentId, StringComparer.OrdinalIgnoreCase);
        var targets = new List<ReplaceDocTargetDto>();

        if (smartReplaceDocs is { Count: > 0 })
        {
            foreach (var item in smartReplaceDocs)
            {
                if (string.IsNullOrWhiteSpace(item.DocumentId)) continue;
                if (!byId.TryGetValue(item.DocumentId.Trim(), out var doc))
                {
                    return ([], 0, 0, $"Không tìm thấy văn bản '{item.DocumentId}' trong hồ sơ '{hosoCode}' để chạy SMART_SYNC.");
                }
                if (doc.WorkflowState is "SIGNED" or "PACKAGED")
                {
                    return ([], 0, 0, $"Văn bản '{doc.DocumentId}' đã ở trạng thái {doc.WorkflowState} (đã khóa ký số/đóng gói), không thể ghi đè ảnh mới.");
                }
                if (item.PageStart < 1 || item.PageEnd < item.PageStart)
                {
                    return ([], 0, 0, $"Dải trang mới ({item.PageStart}-{item.PageEnd}) của văn bản '{doc.DocumentId}' không hợp lệ.");
                }
                var effectiveDocSeq = item.NewSeqNo is int ns and > 0
                    ? ns.ToString("D7")
                    : doc.DocSeq;
                targets.Add(new ReplaceDocTargetDto
                {
                    DocumentId = doc.DocumentId,
                    DocSeq = effectiveDocSeq,
                    PageStart = item.PageStart,
                    PageEnd = item.PageEnd,
                    PdfaObjectKey = doc.PdfaObjectKey,
                    OcrJsonKey = doc.OcrJsonKey
                });
            }
        }

        var deleteIds = new List<string>();
        if (deletedDocumentIds is { Count: > 0 })
        {
            foreach (var rawId in deletedDocumentIds.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!byId.TryGetValue(rawId.Trim(), out var doc))
                {
                    continue;
                }
                if (doc.WorkflowState is "SIGNED" or "PACKAGED")
                {
                    return ([], 0, 0, $"Không thể xóa văn bản '{doc.DocumentId}' vì đã ở trạng thái {doc.WorkflowState} (đã ký số/đóng gói).");
                }
                deleteIds.Add(doc.DocumentId);
            }
        }

        int shiftedCount = 0;
        int deletedCount = 0;
        var validShifts = (shiftedDocs ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s.DocumentId) && s.PageStart >= 1 && s.PageEnd >= s.PageStart && byId.ContainsKey(s.DocumentId.Trim()))
            .ToList();

        foreach (var shift in validShifts)
        {
            var doc = byId[shift.DocumentId.Trim()];
            if (shift.NewSeqNo is int newSeq and > 0 && newSeq != doc.SeqNo && doc.WorkflowState is "SIGNED" or "PACKAGED")
            {
                return ([], 0, 0, $"Không thể đổi thứ tự văn bản '{doc.DocumentId}' (#{doc.SeqNo:D3} -> #{newSeq:D3}) vì đã ở trạng thái {doc.WorkflowState} (đã khóa ký số/đóng gói).");
            }
        }

        // Also collect modified docs whose seq_no changed so tt05_van_bans.seq_no/doc_code updates atomically
        var reorderedModified = (smartReplaceDocs ?? [])
            .Where(m => !string.IsNullOrWhiteSpace(m.DocumentId) && m.NewSeqNo is > 0 && byId.ContainsKey(m.DocumentId.Trim()))
            .ToList();

        if (validShifts.Count > 0 || deleteIds.Count > 0 || reorderedModified.Count > 0)
        {
            await using var conn = CreateConnection();
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();

            var hasTt05 = await conn.ExecuteScalarAsync<bool>("SELECT to_regclass('public.tt05_van_bans') IS NOT NULL;", transaction: tx);

            foreach (var shift in validShifts)
            {
                var docId = shift.DocumentId.Trim();
                var doc = byId[docId];
                var newSoTrang = shift.PageStart == shift.PageEnd
                    ? $"{shift.PageStart}"
                    : $"{shift.PageStart}-{shift.PageEnd}";
                var newSeq = shift.NewSeqNo is int ns and > 0 ? ns : doc.SeqNo;
                var newDocSeq = newSeq.ToString("D7");
                bool seqChanged = newSeq != doc.SeqNo;

                var nOcr = await conn.ExecuteAsync("""
                    UPDATE ocr_documents
                    SET doc_seq = @NewDocSeq,
                        page_start = @PageStart,
                        page_end = @PageEnd,
                        updated_at = NOW()
                    WHERE document_id = @DocumentId
                      AND (page_start <> @PageStart OR page_end <> @PageEnd OR doc_seq <> @NewDocSeq);
                    """, new { DocumentId = docId, NewDocSeq = newDocSeq, shift.PageStart, shift.PageEnd }, tx);

                if (hasTt05)
                {
                    var nVb = await conn.ExecuteAsync("""
                        UPDATE tt05_van_bans
                        SET so_trang = CASE
                                WHEN so_trang IS NULL OR so_trang = ''
                                     OR so_trang = (page_start::text || '-' || page_end::text)
                                     OR so_trang = page_start::text
                                THEN @NewSoTrang
                                ELSE so_trang
                            END,
                            page_start = @PageStart,
                            page_end = @PageEnd,
                            seq_no = CASE
                                WHEN workflow_state NOT IN ('SIGNED', 'PACKAGED') THEN @NewSeq
                                ELSE seq_no
                            END,
                            doc_code = CASE
                                WHEN workflow_state NOT IN ('SIGNED', 'PACKAGED') THEN hoso_code || '.' || @NewDocSeq
                                ELSE doc_code
                            END,
                            row_version = CASE WHEN @SeqChanged THEN row_version + 1 ELSE row_version END,
                            updated_at = NOW()
                        WHERE document_id = @DocumentId
                          AND (page_start <> @PageStart OR page_end <> @PageEnd OR seq_no <> @NewSeq);
                        """, new { DocumentId = docId, shift.PageStart, shift.PageEnd, NewSoTrang = newSoTrang, NewSeq = newSeq, NewDocSeq = newDocSeq, SeqChanged = seqChanged }, tx);
                    if (nOcr == 0 && nVb > 0) nOcr = nVb;
                }

                if (nOcr > 0) shiftedCount++;
            }

            foreach (var mod in reorderedModified)
            {
                var docId = mod.DocumentId.Trim();
                var doc = byId[docId];
                var newSeq = mod.NewSeqNo!.Value;
                if (newSeq == doc.SeqNo) continue;
                var newDocSeq = newSeq.ToString("D7");

                await conn.ExecuteAsync("""
                    UPDATE ocr_documents
                    SET doc_seq = @NewDocSeq, updated_at = NOW()
                    WHERE document_id = @DocumentId;
                    """, new { DocumentId = docId, NewDocSeq = newDocSeq }, tx);

                if (hasTt05)
                {
                    await conn.ExecuteAsync("""
                        UPDATE tt05_van_bans
                        SET seq_no = @NewSeq,
                            doc_code = hoso_code || '.' || @NewDocSeq,
                            updated_at = NOW()
                        WHERE document_id = @DocumentId
                          AND workflow_state NOT IN ('SIGNED', 'PACKAGED');
                        """, new { DocumentId = docId, NewSeq = newSeq, NewDocSeq = newDocSeq }, tx);
                }
            }

            foreach (var delId in deleteIds)
            {
                if (hasTt05)
                {
                    await conn.ExecuteAsync("DELETE FROM qc_field_issues WHERE document_id = @DocumentId;", new { DocumentId = delId }, tx);
                    await conn.ExecuteAsync(
                        "DELETE FROM tt05_van_bans WHERE document_id = @DocumentId AND workflow_state NOT IN ('SIGNED', 'PACKAGED');",
                        new { DocumentId = delId }, tx);
                }
                var nDel = await conn.ExecuteAsync("DELETE FROM ocr_documents WHERE document_id = @DocumentId;", new { DocumentId = delId }, tx);
                if (nDel > 0)
                {
                    deletedCount++;
                    await InsertAuditInternalAsync(
                        conn, tx, "tt05_van_ban", delId, "SMART_SYNC_DELETED_DOC", actorId, actorIp,
                        null, JsonSerializer.Serialize(new { batch_id = batchId, hoso_code = hosoCode }));
                }
            }

            if (shiftedCount > 0 || deletedCount > 0)
            {
                await InsertAuditInternalAsync(
                    conn, tx, "batch", batchId, "SMART_SYNC_PREPARED", actorId, actorIp,
                    null, JsonSerializer.Serialize(new { hoso_code = hosoCode, shifted_count = shiftedCount, deleted_count = deletedCount }));
            }

            await tx.CommitAsync();
        }

        return (targets, shiftedCount, deletedCount, null);
    }

    public async Task<(bool Ok, string? Error)> PrepareReplaceBatchAsync(
        string batchId,
        string hosoCode,
        string actorId,
        string? actorIp)
    {
        var check = await GetBatchSyncCheckAsync(batchId, hosoCode);
        if (!string.IsNullOrWhiteSpace(check.BlockedReason))
        {
            return (false, check.BlockedReason);
        }
        if (!check.CanReplaceBatch)
        {
            return (false, $"Hồ sơ '{hosoCode}' đã có {check.SignedDocs} văn bản ký số và {check.PackagedDocs} văn bản đóng gói — không được phép ghi đè toàn bộ Batch.");
        }

        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var hasTt05 = await conn.ExecuteScalarAsync<bool>("SELECT to_regclass('public.tt05_van_bans') IS NOT NULL;", transaction: tx);
        if (hasTt05)
        {
            await conn.ExecuteAsync("""
                DELETE FROM qc_field_issues
                WHERE document_id IN (SELECT document_id FROM tt05_van_bans WHERE hoso_code = @HosoCode);
                """, new { HosoCode = hosoCode }, tx);
            await conn.ExecuteAsync("DELETE FROM tt05_packages WHERE hoso_code = @HosoCode;", new { HosoCode = hosoCode }, tx);
            await conn.ExecuteAsync("DELETE FROM tt05_van_bans WHERE hoso_code = @HosoCode;", new { HosoCode = hosoCode }, tx);
            await conn.ExecuteAsync("DELETE FROM tt05_hosos WHERE hoso_code = @HosoCode;", new { HosoCode = hosoCode }, tx);
        }

        await conn.ExecuteAsync(
            "DELETE FROM ocr_documents WHERE batch_id = @BatchId OR hoso_code = @HosoCode;",
            new { BatchId = batchId, HosoCode = hosoCode }, tx);

        await conn.ExecuteAsync("""
            UPDATE ocr_jobs
            SET status = 'SUPERSEDED',
                updated_at = NOW()
            WHERE (batch_id = @BatchId OR hoso_code = @HosoCode)
              AND status NOT IN ('SUPERSEDED');
            """, new { BatchId = batchId, HosoCode = hosoCode }, tx);

        await InsertAuditInternalAsync(
            conn, tx, "batch", batchId, "REPLACE_BATCH_PREPARED", actorId, actorIp,
            null, JsonSerializer.Serialize(new { hoso_code = hosoCode }));

        await tx.CommitAsync();
        return (true, null);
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

    public async Task UpdateJobProgressAsync(OcrJobResultEvent progress)
    {
        const string sql = """
            UPDATE ocr_jobs
            SET status = CASE WHEN status = 'CANCEL_REQUESTED' THEN 'CANCEL_REQUESTED' ELSE 'PROCESSING' END,
                current_stage = COALESCE(@Stage, current_stage),
                stage_done = COALESCE(@StageDone, stage_done),
                stage_total = COALESCE(@StageTotal, stage_total),
                stage_unit = COALESCE(@StageUnit, stage_unit),
                node_id = @NodeId,
                total_pages = GREATEST(total_pages, @TotalPages),
                processed_pages = GREATEST(processed_pages, @ProcessedPages),
                elapsed_ms = GREATEST(elapsed_ms, @ElapsedMs),
                pages_per_min = @PagesPerMin,
                updated_at = NOW()
            WHERE job_id = @JobId
              AND status NOT IN ('COMPLETED', 'CANCELLED', 'FAILED');
            """;
        await using var conn = CreateConnection();
        await conn.ExecuteAsync(sql, new
        {
            progress.JobId,
            progress.Stage,
            progress.StageDone,
            progress.StageTotal,
            progress.StageUnit,
            progress.NodeId,
            progress.Metrics.TotalPages,
            progress.Metrics.ProcessedPages,
            progress.Metrics.ElapsedMs,
            progress.Metrics.PagesPerMin
        });
    }

    public async Task ApplyJobResultAsync(OcrJobResultEvent result)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        const string updateJobSql = """
            INSERT INTO ocr_jobs (
                job_id, batch_id, phong_code, hoso_code, manifest_key, idempotency_key,
                status, current_stage, node_id, error_code, error_message,
                total_pages, processed_pages, elapsed_ms, pages_per_min,
                payload_json, completed_at, updated_at
            ) VALUES (
                @JobId, @BatchId, @PhongCode, @HosoCode, '', @JobId,
                @Status, @Status, @NodeId, @ErrorCode, @ErrorMessage,
                @TotalPages, @ProcessedPages, @ElapsedMs, @PagesPerMin,
                '{}'::jsonb, @CompletedAt, NOW()
            )
            ON CONFLICT (job_id) DO UPDATE SET
                status = EXCLUDED.status,
                current_stage = EXCLUDED.status,
                stage_done = CASE WHEN EXCLUDED.status = 'COMPLETED' THEN GREATEST(ocr_jobs.stage_total, @DocCount) ELSE ocr_jobs.stage_done END,
                stage_total = CASE WHEN EXCLUDED.status = 'COMPLETED' THEN GREATEST(ocr_jobs.stage_total, @DocCount) ELSE ocr_jobs.stage_total END,
                stage_unit = CASE WHEN EXCLUDED.status = 'COMPLETED' THEN 'file' ELSE ocr_jobs.stage_unit END,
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
            result.CompletedAt,
            DocCount = result.Documents.Count
        }, tx);

        if (string.Equals(result.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase))
        {
            var effectiveSyncMode = result.SyncMode;
            if (string.IsNullOrWhiteSpace(effectiveSyncMode))
            {
                effectiveSyncMode = await conn.ExecuteScalarAsync<string?>(
                    "SELECT sync_mode FROM ocr_jobs WHERE job_id = @JobId;",
                    new { result.JobId }, tx) ?? "NEW";
            }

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
                    doc_seq = EXCLUDED.doc_seq,
                    page_start = EXCLUDED.page_start,
                    page_end = EXCLUDED.page_end,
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

            var hasTt05 = await conn.ExecuteScalarAsync<bool>(
                "SELECT to_regclass('public.tt05_van_bans') IS NOT NULL;", transaction: tx);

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

                // In REPLACE_DOC / SMART_SYNC mode: preserve ALL user-entered metadata in tt05_van_bans,
                // update page range / pdfa_valid, flag rescan_review_required, and demote PENDING_QC/APPROVED_QC -> IN_PROGRESS
                if (hasTt05 && effectiveSyncMode is "REPLACE_DOC" or "SMART_SYNC")
                {
                    var newSoTrang = pageStart == pageEnd ? $"{pageStart}" : $"{pageStart}-{pageEnd}";
                    var reviewNote = effectiveSyncMode == "SMART_SYNC"
                        ? $"Ảnh văn bản vừa được cập nhật từ trạm Scan (SMART_SYNC • trang {newSoTrang}) — vui lòng kiểm tra lại metadata trước khi gửi QC."
                        : $"Ảnh văn bản vừa được quét lại (REPLACE_DOC • trang {newSoTrang}) — vui lòng kiểm tra lại metadata trước khi gửi QC.";

                    var updatedVb = await conn.ExecuteAsync("""
                        UPDATE tt05_van_bans
                        SET so_trang = CASE
                                WHEN page_start <> @PageStart OR page_end <> @PageEnd
                                     OR so_trang IS NULL OR so_trang = ''
                                THEN @NewSoTrang
                                ELSE so_trang
                            END,
                            page_start = @PageStart,
                            page_end = @PageEnd,
                            so_to = GREATEST(1, @PageEnd - @PageStart + 1),
                            pdfa_object_key = @PdfaObjectKey,
                            ocr_json_key = @OcrJsonKey,
                            pdfa_valid = @PdfaValid,
                            rescan_review_required = TRUE,
                            rescan_review_note = @ReviewNote,
                            workflow_state = CASE
                                WHEN workflow_state IN ('PENDING_QC', 'APPROVED_QC') THEN 'IN_PROGRESS'
                                ELSE workflow_state
                            END,
                            snapshot_hash = CASE
                                WHEN workflow_state IN ('PENDING_QC', 'APPROVED_QC') THEN NULL
                                ELSE snapshot_hash
                            END,
                            row_version = row_version + 1,
                            updated_at = NOW()
                        WHERE document_id = @DocumentId
                          AND workflow_state NOT IN ('SIGNED', 'PACKAGED');
                        """, new
                    {
                        doc.DocumentId,
                        PageStart = pageStart,
                        PageEnd = pageEnd,
                        NewSoTrang = newSoTrang,
                        doc.PdfaObjectKey,
                        doc.OcrJsonKey,
                        doc.PdfaValid,
                        ReviewNote = reviewNote
                    }, tx);

                    if (updatedVb > 0)
                    {
                        await InsertAuditInternalAsync(
                            conn, tx, "tt05_van_ban", doc.DocumentId, "RESCAN_REPLACED_DOC", result.NodeId, null,
                            null, JsonSerializer.Serialize(new { job_id = result.JobId, sync_mode = effectiveSyncMode, page_start = pageStart, page_end = pageEnd }));
                    }
                }
            }

            // In APPEND / SMART_SYNC mode: renumber doc_seq & seq_no strictly by physical page order (page_start ASC, page_end ASC)
            // so documents inserted in the middle of a batch (e.g. pages 203-204 inserted before shifted pages 205-206)
            // receive the exact sequential number (#039) instead of being appended at the end (#040).
            if (effectiveSyncMode is "APPEND" or "SMART_SYNC")
            {
                await conn.ExecuteAsync("""
                    WITH ranked AS (
                        SELECT document_id,
                               ROW_NUMBER() OVER (ORDER BY page_start ASC, page_end ASC, document_id ASC)::int AS new_seq
                        FROM ocr_documents
                        WHERE hoso_code = @HosoCode
                    )
                    UPDATE ocr_documents o
                    SET doc_seq = LPAD(r.new_seq::text, 7, '0'),
                        row_version = o.row_version + 1,
                        updated_at = NOW()
                    FROM ranked r
                    WHERE o.document_id = r.document_id
                      AND o.doc_seq IS DISTINCT FROM LPAD(r.new_seq::text, 7, '0');
                    """, new { result.HosoCode }, tx);

                if (hasTt05)
                {
                    await conn.ExecuteAsync("""
                        WITH ranked AS (
                            SELECT document_id,
                                   ROW_NUMBER() OVER (ORDER BY page_start ASC, page_end ASC, document_id ASC)::int AS new_seq
                            FROM ocr_documents
                            WHERE hoso_code = @HosoCode
                        )
                        UPDATE tt05_van_bans v
                        SET seq_no = r.new_seq,
                            doc_code = v.hoso_code || '.' || LPAD(r.new_seq::text, 7, '0'),
                            row_version = v.row_version + 1,
                            updated_at = NOW()
                        FROM ranked r
                        WHERE v.document_id = r.document_id
                          AND v.hoso_code = @HosoCode
                          AND v.workflow_state NOT IN ('SIGNED', 'PACKAGED')
                          AND (v.seq_no <> r.new_seq OR v.doc_code IS DISTINCT FROM (v.hoso_code || '.' || LPAD(r.new_seq::text, 7, '0')));
                        """, new { result.HosoCode }, tx);

                    await conn.ExecuteAsync("""
                        UPDATE tt05_hosos
                        SET workflow_state = 'IN_PROGRESS',
                            updated_at = NOW()
                        WHERE hoso_code = @HosoCode
                          AND workflow_state NOT IN ('PACKAGED');
                        """, new { result.HosoCode }, tx);
                }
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

