using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using Mod04.IndexingApi.Configuration;
using Npgsql;

namespace Mod04.IndexingApi.Data;

public sealed class BatchSummaryDto
{
    public string BatchId { get; set; } = string.Empty;
    public string LatestJobId { get; set; } = string.Empty;
    public string PhongCode { get; set; } = string.Empty;
    public string HosoCode { get; set; } = string.Empty;
    public string ManifestKey { get; set; } = string.Empty;
    public string PriorityTier { get; set; } = "normal";
    public string OcrStatus { get; set; } = "QUEUED";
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

    public int TotalDocs { get; set; }
    public int LowConfidenceDocs { get; set; }
    public int PendingIndexingDocs { get; set; }
    public int PendingQcDocs { get; set; }
    public int RejectedQcDocs { get; set; }
    public int ApprovedQcDocs { get; set; }
    public int SignedDocs { get; set; }
    public int PackagedDocs { get; set; }
    public int PackageCount { get; set; }

    /// <summary>PROCESSING | WORKING | COMPLETED | FAILED | RESET</summary>
    public string OverallStatus { get; set; } = "WORKING";
}

public sealed class BatchJobRecord
{
    public string JobId { get; set; } = string.Empty;
    public string BatchId { get; set; } = string.Empty;
    public string PhongCode { get; set; } = string.Empty;
    public string HosoCode { get; set; } = string.Empty;
    public string ManifestKey { get; set; } = string.Empty;
    public string PriorityTier { get; set; } = "normal";
    public int Priority { get; set; } = 5;
    public string Status { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = "{}";
}

public sealed class BatchCleanupKeys
{
    public string HosoCode { get; set; } = string.Empty;
    public string PhongCode { get; set; } = string.Empty;
    public string ManifestKey { get; set; } = string.Empty;
    public List<string> JobIds { get; set; } = [];
    public List<string> CleanKeys { get; set; } = [];
    public List<string> SignedKeys { get; set; } = [];
    public List<string> PackageKeys { get; set; } = [];
    public int AffectedDocs { get; set; }
}

public sealed class BatchManagementRepository(IOptions<IndexingApiOptions> options)
{
    private NpgsqlConnection CreateConnection() => new(options.Value.PostgresConnectionString);

    public async Task<List<BatchSummaryDto>> ListBatchesAsync(int limit = 100)
    {
        limit = Math.Clamp(limit, 1, 300);
        const string sql = """
            WITH latest_jobs AS (
                SELECT DISTINCT ON (batch_id)
                    job_id, batch_id, phong_code, hoso_code, manifest_key,
                    priority_tier, status, current_stage, stage_done, stage_total, stage_unit,
                    node_id, error_code, error_message, total_pages, processed_pages,
                    elapsed_ms, pages_per_min, created_at, updated_at, completed_at
                FROM ocr_jobs
                WHERE status <> 'SUPERSEDED'
                ORDER BY batch_id, created_at DESC
            ),
            vb_stats AS (
                SELECT
                    hoso_code,
                    COUNT(*)::int AS total_docs,
                    MAX(page_end)::int AS max_page_end,
                    COUNT(*) FILTER (WHERE low_confidence_flag = TRUE)::int AS low_conf_docs,
                    COUNT(*) FILTER (WHERE workflow_state IN ('READY_FOR_INDEXING', 'IN_PROGRESS'))::int AS pending_indexing_docs,
                    COUNT(*) FILTER (WHERE workflow_state = 'PENDING_QC')::int AS pending_qc_docs,
                    COUNT(*) FILTER (WHERE workflow_state = 'REJECTED_FIELD_LEVEL')::int AS rejected_qc_docs,
                    COUNT(*) FILTER (WHERE workflow_state = 'APPROVED_QC')::int AS approved_qc_docs,
                    COUNT(*) FILTER (WHERE workflow_state = 'SIGNED')::int AS signed_docs,
                    COUNT(*) FILTER (WHERE workflow_state = 'PACKAGED')::int AS packaged_docs
                FROM tt05_van_bans
                GROUP BY hoso_code
            ),
            ocr_stats AS (
                SELECT
                    hoso_code,
                    COUNT(*)::int AS total_docs,
                    MAX(page_end)::int AS max_page_end,
                    COUNT(*) FILTER (WHERE low_confidence_flag = TRUE)::int AS low_conf_docs
                FROM ocr_documents
                GROUP BY hoso_code
            ),
            pkg_stats AS (
                SELECT hoso_code, COUNT(*)::int AS pkg_count
                FROM tt05_packages
                GROUP BY hoso_code
            )
            SELECT
                j.batch_id AS BatchId,
                j.job_id AS LatestJobId,
                j.phong_code AS PhongCode,
                j.hoso_code AS HosoCode,
                j.manifest_key AS ManifestKey,
                j.priority_tier AS PriorityTier,
                j.status AS OcrStatus,
                j.current_stage AS CurrentStage,
                COALESCE(j.stage_done, 0) AS StageDone,
                COALESCE(j.stage_total, 0) AS StageTotal,
                j.stage_unit AS StageUnit,
                j.node_id AS NodeId,
                j.error_code AS ErrorCode,
                j.error_message AS ErrorMessage,
                GREATEST(j.total_pages, COALESCE(v.max_page_end, o.max_page_end, 0)) AS TotalPages,
                CASE
                    WHEN j.status = 'COMPLETED' THEN GREATEST(j.processed_pages, COALESCE(v.max_page_end, o.max_page_end, 0))
                    ELSE j.processed_pages
                END AS ProcessedPages,
                j.elapsed_ms AS ElapsedMs,
                j.pages_per_min AS PagesPerMin,
                j.created_at AS CreatedAt,
                j.updated_at AS UpdatedAt,
                j.completed_at AS CompletedAt,
                COALESCE(v.total_docs, o.total_docs, 0) AS TotalDocs,
                COALESCE(v.low_conf_docs, o.low_conf_docs, 0) AS LowConfidenceDocs,
                COALESCE(v.pending_indexing_docs, COALESCE(o.total_docs, 0)) AS PendingIndexingDocs,
                COALESCE(v.pending_qc_docs, 0) AS PendingQcDocs,
                COALESCE(v.rejected_qc_docs, 0) AS RejectedQcDocs,
                COALESCE(v.approved_qc_docs, 0) AS ApprovedQcDocs,
                COALESCE(v.signed_docs, 0) AS SignedDocs,
                COALESCE(v.packaged_docs, 0) AS PackagedDocs,
                COALESCE(p.pkg_count, 0) AS PackageCount
            FROM latest_jobs j
            LEFT JOIN vb_stats v ON v.hoso_code = j.hoso_code
            LEFT JOIN ocr_stats o ON o.hoso_code = j.hoso_code
            LEFT JOIN pkg_stats p ON p.hoso_code = j.hoso_code
            ORDER BY j.updated_at DESC
            LIMIT @Limit;
            """;

        await using var conn = CreateConnection();
        var list = (await conn.QueryAsync<BatchSummaryDto>(sql, new { Limit = limit })).ToList();
        foreach (var b in list)
        {
            b.OverallStatus = ComputeOverallStatus(b);
        }
        return list;
    }

    public static string ComputeOverallStatus(BatchSummaryDto b)
    {
        if (b.OcrStatus is "QUEUED" or "PROCESSING" or "CANCEL_REQUESTED")
            return "PROCESSING";
        if (b.OcrStatus == "RESET")
            return "RESET";
        if (b.OcrStatus is "FAILED" or "CANCELLED")
            return "FAILED";
        if (b.OcrStatus == "COMPLETED" && b.TotalDocs > 0 && (b.SignedDocs + b.PackagedDocs) >= b.TotalDocs)
            return "COMPLETED";
        return "WORKING";
    }

    public async Task<BatchJobRecord?> GetLatestBatchJobAsync(string batchId)
    {
        const string sql = """
            SELECT job_id AS JobId, batch_id AS BatchId, phong_code AS PhongCode,
                   hoso_code AS HosoCode, manifest_key AS ManifestKey,
                   priority_tier AS PriorityTier, priority AS Priority,
                   status AS Status, payload_json::text AS PayloadJson
            FROM ocr_jobs
            WHERE batch_id = @BatchId
            ORDER BY created_at DESC
            LIMIT 1;
            """;
        await using var conn = CreateConnection();
        return await conn.QuerySingleOrDefaultAsync<BatchJobRecord>(sql, new { BatchId = batchId });
    }

    public async Task<List<string>> GetActiveJobIdsForBatchAsync(string batchId)
    {
        const string sql = """
            SELECT job_id FROM ocr_jobs
            WHERE batch_id = @BatchId AND status IN ('QUEUED', 'PROCESSING');
            """;
        await using var conn = CreateConnection();
        return (await conn.QueryAsync<string>(sql, new { BatchId = batchId })).ToList();
    }

    public async Task<List<string>> GetAllActiveJobIdsAsync()
    {
        const string sql = "SELECT job_id FROM ocr_jobs WHERE status IN ('QUEUED', 'PROCESSING');";
        await using var conn = CreateConnection();
        return (await conn.QueryAsync<string>(sql)).ToList();
    }

    /// <summary>
    /// Reset ONLY indexing/QC/signing/packaging metadata for a batch while preserving OCR PDF/A &amp; OCR JSON.
    /// Restores tt05_van_bans back to initial MOD-02 suggested_fields &amp; READY_FOR_INDEXING.
    /// </summary>
    public async Task<BatchCleanupKeys?> ResetIndexingForBatchAsync(string batchId, string actorId, string? actorIp)
    {
        var job = await GetLatestBatchJobAsync(batchId);
        if (job is null) return null;

        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var signedKeys = (await conn.QueryAsync<string>(
            "SELECT signed_object_key FROM tt05_van_bans WHERE hoso_code = @HosoCode AND signed_object_key IS NOT NULL;",
            new { job.HosoCode }, tx)).ToList();

        var pkgKeys = (await conn.QueryAsync<string>(
            "SELECT object_key FROM tt05_packages WHERE hoso_code = @HosoCode;",
            new { job.HosoCode }, tx)).ToList();

        await conn.ExecuteAsync("""
            DELETE FROM qc_field_issues
            WHERE document_id IN (SELECT document_id FROM tt05_van_bans WHERE hoso_code = @HosoCode);
            """, new { job.HosoCode }, tx);

        await conn.ExecuteAsync("DELETE FROM tt05_packages WHERE hoso_code = @HosoCode;", new { job.HosoCode }, tx);

        var resetDocs = await conn.ExecuteAsync("""
            UPDATE tt05_van_bans v
            SET loai_van_ban = NULLIF(o.suggested_fields->>'loai_van_ban', ''),
                so_ky_hieu = NULLIF(o.suggested_fields->>'so_ky_hieu', ''),
                ngay_ban_hanh = NULLIF(o.suggested_fields->>'ngay_ban_hanh', ''),
                co_quan_ban_hanh = NULLIF(o.suggested_fields->>'co_quan_ban_hanh', ''),
                trich_yeu = NULLIF(o.suggested_fields->>'trich_yeu', ''),
                nguoi_ky = NULLIF(o.suggested_fields->>'nguoi_ky', ''),
                chuc_vu_nguoi_ky = NULLIF(o.suggested_fields->>'chuc_vu_nguoi_ky', ''),
                ngon_ngu = 'Tiếng Việt',
                do_mat = 'Thường',
                do_khan = 'Thường',
                muc_do_tin_cay = 'Bản chính',
                noi_nhan = NULL,
                tu_khoa = NULL,
                tinh_trang_vat_ly = 'Bình thường',
                but_tich = NULL,
                ghi_chu = NULL,
                dynamic_fields = '{}'::jsonb,
                workflow_state = 'READY_FOR_INDEXING',
                assigned_to_user_id = NULL,
                snapshot_hash = NULL,
                qc_reviewed_by = NULL,
                qc_reviewed_at = NULL,
                signed_object_key = NULL,
                signed_sha256 = NULL,
                signed_by = NULL,
                signed_org = NULL,
                signed_at = NULL,
                signature_mode = NULL,
                signature_verified = FALSE,
                row_version = v.row_version + 1,
                updated_at = NOW()
            FROM ocr_documents o
            WHERE v.document_id = o.document_id AND v.hoso_code = @HosoCode;
            """, new { job.HosoCode }, tx);

        await conn.ExecuteAsync("""
            UPDATE ocr_documents
            SET workflow_state = 'READY_FOR_INDEXING',
                row_version = row_version + 1,
                updated_at = NOW()
            WHERE hoso_code = @HosoCode;
            """, new { job.HosoCode }, tx);

        await conn.ExecuteAsync("""
            UPDATE tt05_hosos
            SET workflow_state = 'READY_FOR_INDEXING',
                muc_luc_so = NULL, hop_so = NULL, ho_so_so = NULL,
                tieu_de_ho_so = hoso_code,
                thoi_gian_bat_dau = NULL, thoi_gian_ket_thuc = NULL,
                ky_hieu_thong_tin = NULL, tu_khoa = NULL,
                nguoi_lap_ho_so = NULL, ghi_chu = NULL,
                dynamic_fields = '{}'::jsonb,
                row_version = row_version + 1,
                updated_at = NOW()
            WHERE hoso_code = @HosoCode;
            """, new { job.HosoCode }, tx);

        await conn.ExecuteAsync("""
            INSERT INTO audit_logs (entity_type, entity_id, action, actor_id, actor_ip, new_values)
            VALUES ('batch', @BatchId, 'RESET_BATCH_INDEXING', @ActorId, @ActorIp, CAST(@Val AS jsonb));
            """, new
        {
            BatchId = batchId,
            ActorId = actorId,
            ActorIp = actorIp,
            Val = JsonSerializer.Serialize(new { hoso_code = job.HosoCode, reset_docs = resetDocs })
        }, tx);

        await tx.CommitAsync();

        return new BatchCleanupKeys
        {
            HosoCode = job.HosoCode,
            PhongCode = job.PhongCode,
            ManifestKey = job.ManifestKey,
            SignedKeys = signedKeys,
            PackageKeys = pkgKeys,
            AffectedDocs = resetDocs
        };
    }

    /// <summary>
    /// Reset all post-scan data (OCR + Indexing + QC + Signing + Packaging) for a batch,
    /// keeping the batch entry and raw-scan images intact so Re-OCR can run anytime.
    /// </summary>
    public async Task<BatchCleanupKeys?> ResetBatchPostScanAsync(string batchId, string actorId, string? actorIp)
    {
        var job = await GetLatestBatchJobAsync(batchId);
        if (job is null) return null;

        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var keys = await CollectBatchObjectKeysAsync(conn, tx, batchId, job.HosoCode);

        await conn.ExecuteAsync("""
            DELETE FROM qc_field_issues
            WHERE document_id IN (SELECT document_id FROM tt05_van_bans WHERE hoso_code = @HosoCode);
            """, new { job.HosoCode }, tx);
        await conn.ExecuteAsync("DELETE FROM tt05_packages WHERE hoso_code = @HosoCode;", new { job.HosoCode }, tx);
        var deletedDocs = await conn.ExecuteAsync("DELETE FROM tt05_van_bans WHERE hoso_code = @HosoCode;", new { job.HosoCode }, tx);
        await conn.ExecuteAsync("DELETE FROM ocr_documents WHERE batch_id = @BatchId OR hoso_code = @HosoCode;", new { BatchId = batchId, job.HosoCode }, tx);
        await conn.ExecuteAsync("DELETE FROM tt05_hosos WHERE hoso_code = @HosoCode;", new { job.HosoCode }, tx);

        await conn.ExecuteAsync("""
            UPDATE ocr_jobs
            SET status = 'RESET',
                current_stage = 'RESET',
                stage_done = 0,
                stage_total = 0,
                stage_unit = NULL,
                processed_pages = 0,
                elapsed_ms = 0,
                pages_per_min = 0,
                error_code = NULL,
                error_message = NULL,
                completed_at = NULL,
                row_version = row_version + 1,
                updated_at = NOW()
            WHERE batch_id = @BatchId;
            """, new { BatchId = batchId }, tx);

        await conn.ExecuteAsync("""
            INSERT INTO audit_logs (entity_type, entity_id, action, actor_id, actor_ip, new_values)
            VALUES ('batch', @BatchId, 'RESET_BATCH', @ActorId, @ActorIp, CAST(@Val AS jsonb));
            """, new
        {
            BatchId = batchId,
            ActorId = actorId,
            ActorIp = actorIp,
            Val = JsonSerializer.Serialize(new { hoso_code = job.HosoCode, deleted_docs = deletedDocs })
        }, tx);

        await tx.CommitAsync();

        keys.HosoCode = job.HosoCode;
        keys.PhongCode = job.PhongCode;
        keys.ManifestKey = job.ManifestKey;
        keys.AffectedDocs = deletedDocs;
        return keys;
    }

    /// <summary>
    /// Permanently delete a batch from PostgreSQL (all jobs, OCR docs, TT05 metadata, QC issues, packages).
    /// Returns all S3 object keys + manifest prefix so caller can clean up all 4 RustFS buckets.
    /// </summary>
    public async Task<BatchCleanupKeys?> DeleteBatchAsync(string batchId, string actorId, string? actorIp)
    {
        var job = await GetLatestBatchJobAsync(batchId);
        if (job is null) return null;

        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var keys = await CollectBatchObjectKeysAsync(conn, tx, batchId, job.HosoCode);

        await conn.ExecuteAsync("""
            DELETE FROM qc_field_issues
            WHERE document_id IN (SELECT document_id FROM tt05_van_bans WHERE hoso_code = @HosoCode);
            """, new { job.HosoCode }, tx);
        await conn.ExecuteAsync("DELETE FROM tt05_packages WHERE hoso_code = @HosoCode;", new { job.HosoCode }, tx);
        var deletedDocs = await conn.ExecuteAsync("DELETE FROM tt05_van_bans WHERE hoso_code = @HosoCode;", new { job.HosoCode }, tx);
        await conn.ExecuteAsync("DELETE FROM ocr_documents WHERE batch_id = @BatchId OR hoso_code = @HosoCode;", new { BatchId = batchId, job.HosoCode }, tx);
        await conn.ExecuteAsync("DELETE FROM ocr_jobs WHERE batch_id = @BatchId;", new { BatchId = batchId }, tx);
        await conn.ExecuteAsync("DELETE FROM tt05_hosos WHERE hoso_code = @HosoCode;", new { job.HosoCode }, tx);
        await conn.ExecuteAsync("""
            DELETE FROM tt05_phongs p
            WHERE p.phong_code = @PhongCode
              AND NOT EXISTS (SELECT 1 FROM tt05_hosos h WHERE h.phong_code = p.phong_code);
            """, new { job.PhongCode }, tx);

        await conn.ExecuteAsync("""
            INSERT INTO audit_logs (entity_type, entity_id, action, actor_id, actor_ip, new_values)
            VALUES ('batch', @BatchId, 'DELETE_BATCH', @ActorId, @ActorIp, CAST(@Val AS jsonb));
            """, new
        {
            BatchId = batchId,
            ActorId = actorId,
            ActorIp = actorIp,
            Val = JsonSerializer.Serialize(new { hoso_code = job.HosoCode, phong_code = job.PhongCode, deleted_docs = deletedDocs })
        }, tx);

        await tx.CommitAsync();

        keys.HosoCode = job.HosoCode;
        keys.PhongCode = job.PhongCode;
        keys.ManifestKey = job.ManifestKey;
        keys.AffectedDocs = deletedDocs;
        return keys;
    }

    /// <summary>
    /// Full system data wipe equivalent to reset-staging-data.ps1 step 1:
    /// Truncates operational tables while preserving auth_users, auth_roles,
    /// tt05_field_definitions, tt05_lookup_catalogs, tt05_schema_migrations &amp; worker_configs.
    /// </summary>
    public async Task<string[]> ResetAllSystemDataAsync()
    {
        const string sql = """
            DO $$
            DECLARE
                existing text[];
            BEGIN
                SELECT array_agg(t) INTO existing
                FROM unnest(ARRAY[
                    'qc_field_issues',
                    'tt05_packages',
                    'tt05_van_bans',
                    'tt05_hosos',
                    'tt05_phongs',
                    'ocr_documents',
                    'ocr_jobs',
                    'audit_logs'
                ]) AS t
                WHERE to_regclass('public.' || t) IS NOT NULL;

                IF existing IS NOT NULL THEN
                    EXECUTE 'TRUNCATE TABLE ' || array_to_string(existing, ', ') || ' RESTART IDENTITY CASCADE';
                END IF;
            END $$;
            """;

        await using var conn = CreateConnection();
        await conn.ExecuteAsync(sql);
        return
        [
            "qc_field_issues",
            "tt05_packages",
            "tt05_van_bans",
            "tt05_hosos",
            "tt05_phongs",
            "ocr_documents",
            "ocr_jobs",
            "audit_logs"
        ];
    }

    private static async Task<BatchCleanupKeys> CollectBatchObjectKeysAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string batchId, string hosoCode)
    {
        var jobIds = (await conn.QueryAsync<string>(
            "SELECT job_id FROM ocr_jobs WHERE batch_id = @BatchId;", new { BatchId = batchId }, tx)).ToList();

        var cleanKeys = new List<string>();
        var vbClean = await conn.QueryAsync<(string? Pdf, string? Ocr)>(
            "SELECT pdfa_object_key, ocr_json_key FROM tt05_van_bans WHERE hoso_code = @HosoCode;",
            new { HosoCode = hosoCode }, tx);
        foreach (var (pdf, ocr) in vbClean)
        {
            if (!string.IsNullOrWhiteSpace(pdf)) cleanKeys.Add(pdf);
            if (!string.IsNullOrWhiteSpace(ocr)) cleanKeys.Add(ocr);
        }

        var docClean = await conn.QueryAsync<(string? Pdf, string? Ocr)>(
            "SELECT pdfa_object_key, ocr_json_key FROM ocr_documents WHERE batch_id = @BatchId OR hoso_code = @HosoCode;",
            new { BatchId = batchId, HosoCode = hosoCode }, tx);
        foreach (var (pdf, ocr) in docClean)
        {
            if (!string.IsNullOrWhiteSpace(pdf)) cleanKeys.Add(pdf);
            if (!string.IsNullOrWhiteSpace(ocr)) cleanKeys.Add(ocr);
        }

        var signedKeys = (await conn.QueryAsync<string>(
            "SELECT signed_object_key FROM tt05_van_bans WHERE hoso_code = @HosoCode AND signed_object_key IS NOT NULL;",
            new { HosoCode = hosoCode }, tx)).ToList();

        var pkgKeys = (await conn.QueryAsync<string>(
            "SELECT object_key FROM tt05_packages WHERE hoso_code = @HosoCode;",
            new { HosoCode = hosoCode }, tx)).ToList();

        return new BatchCleanupKeys
        {
            JobIds = jobIds,
            CleanKeys = cleanKeys.Distinct().ToList(),
            SignedKeys = signedKeys.Distinct().ToList(),
            PackageKeys = pkgKeys.Distinct().ToList()
        };
    }
}

