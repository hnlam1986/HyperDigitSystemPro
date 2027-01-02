using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Mod04.IndexingApi.Configuration;
using Mod04.IndexingApi.Contracts;
using Mod04.IndexingApi.Data;
using Mod04.IndexingApi.Services;
using StackExchange.Redis;

namespace Mod04.IndexingApi.Controllers;

public sealed class ResetAllRequest
{
    public string ConfirmText { get; set; } = string.Empty;
}

public sealed class ReOcrBatchRequest
{
    public string? PriorityTier { get; set; }
}

[ApiController]
[Route("api/v1/admin/batches")]
public sealed class BatchesController(
    BatchManagementRepository repository,
    RustFsStorageService storage,
    IConnectionMultiplexer redis,
    IHttpClientFactory httpClientFactory,
    IOptions<IndexingApiOptions> options,
    ILogger<BatchesController> logger) : ControllerBase
{
    private AuthenticatedUser? CurrentUser =>
        HttpContext.Items.TryGetValue("AuthUser", out var u) ? u as AuthenticatedUser : null;

    private string GetActorId() =>
        CurrentUser?.Username ?? Request.Headers["X-Actor-Id"].FirstOrDefault() ?? "ops-admin";

    private bool HasBatchManagePermission() =>
        CurrentUser is null
        || CurrentUser.RoleCode.Equals("ADMIN", StringComparison.OrdinalIgnoreCase)
        || CurrentUser.Permissions.Contains("ops.manage")
        || CurrentUser.Permissions.Contains("admin.users");

    private bool IsAdmin() =>
        CurrentUser is not null
        && (CurrentUser.RoleCode.Equals("ADMIN", StringComparison.OrdinalIgnoreCase)
            || CurrentUser.Permissions.Contains("admin.users"));

    [HttpGet]
    public async Task<IActionResult> ListAsync(
        [FromQuery] string? status = null,
        [FromQuery] string? search = null,
        [FromQuery] int limit = 100)
    {
        var all = await repository.ListBatchesAsync(limit);
        IEnumerable<BatchSummaryDto> filtered = all;

        if (!string.IsNullOrWhiteSpace(status) && !status.Equals("ALL", StringComparison.OrdinalIgnoreCase))
        {
            var st = status.Trim().ToUpperInvariant();
            filtered = st switch
            {
                "ACTIVE" => filtered.Where(b => b.OverallStatus is "PROCESSING" or "WORKING"),
                _ => filtered.Where(b => b.OverallStatus.Equals(st, StringComparison.OrdinalIgnoreCase)
                                      || b.OcrStatus.Equals(st, StringComparison.OrdinalIgnoreCase))
            };
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var q = search.Trim();
            filtered = filtered.Where(b =>
                b.BatchId.Contains(q, StringComparison.OrdinalIgnoreCase)
                || b.HosoCode.Contains(q, StringComparison.OrdinalIgnoreCase)
                || b.PhongCode.Contains(q, StringComparison.OrdinalIgnoreCase)
                || b.LatestJobId.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        var items = filtered.ToList();
        return Ok(new
        {
            summary = new
            {
                total_batches = all.Count,
                processing_batches = all.Count(b => b.OverallStatus == "PROCESSING"),
                working_batches = all.Count(b => b.OverallStatus == "WORKING"),
                completed_batches = all.Count(b => b.OverallStatus == "COMPLETED"),
                failed_batches = all.Count(b => b.OverallStatus == "FAILED"),
                reset_batches = all.Count(b => b.OverallStatus == "RESET"),
                total_pages = all.Sum(b => b.TotalPages),
                processed_pages = all.Sum(b => b.ProcessedPages),
                total_docs = all.Sum(b => b.TotalDocs),
                pending_indexing_docs = all.Sum(b => b.PendingIndexingDocs),
                pending_qc_docs = all.Sum(b => b.PendingQcDocs),
                signed_docs = all.Sum(b => b.SignedDocs + b.PackagedDocs)
            },
            items
        });
    }

    /// <summary>
    /// Reset ONLY indexing/QC/signing/packaging metadata for a batch (keeps OCR PDF/A &amp; OCR JSON intact).
    /// </summary>
    [HttpPost("{batchId}/reset-indexing")]
    public async Task<IActionResult> ResetIndexingAsync([FromRoute] string batchId, CancellationToken ct)
    {
        if (!HasBatchManagePermission())
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Bạn không có quyền thực hiện Reset Biên mục." });

        var actor = GetActorId();
        var res = await repository.ResetIndexingForBatchAsync(
            batchId, actor, HttpContext.Connection.RemoteIpAddress?.ToString());
        if (res is null)
            return NotFound(new { error = $"Không tìm thấy batch '{batchId}'." });

        var delSigned = await storage.DeleteObjectKeysAsync("signed", res.SignedKeys, ct);
        var delPkg = await storage.DeleteObjectKeysAsync("packages", res.PackageKeys, ct);
        await ClearRedisHoSoLockAsync(res.HosoCode);

        logger.LogInformation(
            "Reset indexing for batch {BatchId} (hoso={Hoso}, docs={Docs}, signedDeleted={DelSigned}, pkgDeleted={DelPkg}) by {Actor}",
            batchId, res.HosoCode, res.AffectedDocs, delSigned, delPkg, actor);

        return Ok(new
        {
            batch_id = batchId,
            hoso_code = res.HosoCode,
            reset_docs = res.AffectedDocs,
            deleted_signed_objects = delSigned,
            deleted_package_objects = delPkg
        });
    }

    /// <summary>
    /// Reset all post-scan data (OCR + Indexing + QC + Signing + Packaging) for a batch, keeping raw-scan intact.
    /// </summary>
    [HttpPost("{batchId}/reset")]
    public async Task<IActionResult> ResetBatchAsync([FromRoute] string batchId, CancellationToken ct)
    {
        if (!HasBatchManagePermission())
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Bạn không có quyền thực hiện Reset Batch." });

        await CancelActiveJobsForBatchAsync(batchId, "Reset batch requested", ct);

        var actor = GetActorId();
        var res = await repository.ResetBatchPostScanAsync(
            batchId, actor, HttpContext.Connection.RemoteIpAddress?.ToString());
        if (res is null)
            return NotFound(new { error = $"Không tìm thấy batch '{batchId}'." });

        var delClean = await storage.DeleteObjectKeysAsync("clean", res.CleanKeys, ct);
        var delSigned = await storage.DeleteObjectKeysAsync("signed", res.SignedKeys, ct);
        var delPkg = await storage.DeleteObjectKeysAsync("packages", res.PackageKeys, ct);
        await ClearRedisBatchKeysAsync(res.HosoCode, res.JobIds);

        logger.LogInformation(
            "Reset batch {BatchId} (hoso={Hoso}, cleanDel={DelClean}, signedDel={DelSigned}, pkgDel={DelPkg}) by {Actor}",
            batchId, res.HosoCode, delClean, delSigned, delPkg, actor);

        return Ok(new
        {
            batch_id = batchId,
            hoso_code = res.HosoCode,
            deleted_docs = res.AffectedDocs,
            deleted_clean_objects = delClean,
            deleted_signed_objects = delSigned,
            deleted_package_objects = delPkg
        });
    }

    /// <summary>
    /// Re-OCR an entire batch from its raw-scan manifest.json (resets old OCR/indexing/QC/signed data first, then enqueues a fresh job to MOD-03).
    /// </summary>
    [HttpPost("{batchId}/re-ocr")]
    public async Task<IActionResult> ReOcrBatchAsync(
        [FromRoute] string batchId,
        [FromBody] ReOcrBatchRequest? request,
        CancellationToken ct)
    {
        if (!HasBatchManagePermission())
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Bạn không có quyền chạy Re-OCR." });

        var origJob = await repository.GetLatestBatchJobAsync(batchId);
        if (origJob is null)
            return NotFound(new { error = $"Không tìm thấy batch '{batchId}'." });

        if (string.IsNullOrWhiteSpace(origJob.ManifestKey))
            return BadRequest(new { error = $"Batch '{batchId}' không có manifest_key trong raw-scan để chạy lại OCR." });

        // 1. Cancel running job(s) & clean old post-scan data
        await CancelActiveJobsForBatchAsync(batchId, "Re-OCR requested", ct);
        var actor = GetActorId();
        var cleaned = await repository.ResetBatchPostScanAsync(
            batchId, actor, HttpContext.Connection.RemoteIpAddress?.ToString());
        if (cleaned is not null)
        {
            await storage.DeleteObjectKeysAsync("clean", cleaned.CleanKeys, ct);
            await storage.DeleteObjectKeysAsync("signed", cleaned.SignedKeys, ct);
            await storage.DeleteObjectKeysAsync("packages", cleaned.PackageKeys, ct);
            await ClearRedisBatchKeysAsync(cleaned.HosoCode, cleaned.JobIds);
        }

        // 2. Parse original payload_json parameters (languages, dpi_mode, target_max_kb, node_affinity)
        var languages = new List<string> { "vi", "en" };
        string dpiMode = "ADMIN_300";
        int targetMaxKb = 200;
        string? nodeAffinity = null;
        try
        {
            var payload = JsonNode.Parse(origJob.PayloadJson) as JsonObject;
            if (payload?["languages"] is JsonArray arr && arr.Count > 0)
            {
                var parsedLangs = arr.Select(n => n?.GetValue<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Cast<string>().ToList();
                if (parsedLangs.Count > 0) languages = parsedLangs;
            }
            if (payload?["dpi_mode"]?.GetValue<string>() is string dm && !string.IsNullOrWhiteSpace(dm))
                dpiMode = dm;
            if (payload?["target_max_kb"]?.GetValue<int>() is int kb && kb >= 50)
                targetMaxKb = kb;
            nodeAffinity = payload?["node_affinity"]?.GetValue<string>();
        }
        catch
        {
            // Keep safe defaults
        }

        // 3. Enqueue a fresh job on MOD-03 Orchestrator
        var mod03Url = $"{options.Value.Mod03BaseUrl.TrimEnd('/')}/api/v1/jobs/enqueue";
        var enqueuePayload = new
        {
            batch_id = origJob.BatchId,
            phong_code = origJob.PhongCode,
            hoso_code = origJob.HosoCode,
            manifest_key = origJob.ManifestKey,
            idempotency_key = $"{origJob.BatchId}::reocr::{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
            languages,
            dpi_mode = dpiMode,
            target_max_kb = targetMaxKb,
            priority_tier = string.IsNullOrWhiteSpace(request?.PriorityTier) ? origJob.PriorityTier : request.PriorityTier,
            priority = origJob.Priority,
            node_affinity = nodeAffinity
        };

        var client = httpClientFactory.CreateClient();
        using var httpReq = new HttpRequestMessage(HttpMethod.Post, mod03Url)
        {
            Content = JsonContent.Create(enqueuePayload)
        };
        httpReq.Headers.TryAddWithoutValidation("X-Actor-Id", actor);

        using var resp = await client.SendAsync(httpReq, ct);
        var respBody = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            logger.LogError("Re-OCR enqueue on MOD-03 failed ({Status}): {Body}", resp.StatusCode, respBody);
            return StatusCode(StatusCodes.Status502BadGateway, new
            {
                error = $"Đã xóa dữ liệu OCR cũ nhưng gọi MOD-03 enqueue thất bại (HTTP {(int)resp.StatusCode}): {respBody}"
            });
        }

        string? newJobId = null;
        try
        {
            newJobId = JsonNode.Parse(respBody)?["job_id"]?.GetValue<string>();
        }
        catch
        {
            // Ignore parse error
        }

        logger.LogInformation("Re-OCR enqueued for batch {BatchId} -> new job {NewJobId} by {Actor}", batchId, newJobId, actor);
        return Accepted(new
        {
            batch_id = batchId,
            new_job_id = newJobId,
            status = "QUEUED"
        });
    }

    /// <summary>
    /// Permanently delete a batch and all its files across all 4 RustFS buckets (raw-scan, pdfa-clean, signed, packages).
    /// </summary>
    [HttpDelete("{batchId}")]
    public async Task<IActionResult> DeleteBatchAsync([FromRoute] string batchId, CancellationToken ct)
    {
        if (!HasBatchManagePermission())
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Bạn không có quyền xóa Batch." });

        await CancelActiveJobsForBatchAsync(batchId, "Delete batch requested", ct);

        var actor = GetActorId();
        var res = await repository.DeleteBatchAsync(
            batchId, actor, HttpContext.Connection.RemoteIpAddress?.ToString());
        if (res is null)
            return NotFound(new { error = $"Không tìm thấy batch '{batchId}'." });

        var delClean = await storage.DeleteObjectKeysAsync("clean", res.CleanKeys, ct);
        var delSigned = await storage.DeleteObjectKeysAsync("signed", res.SignedKeys, ct);
        var delPkg = await storage.DeleteObjectKeysAsync("packages", res.PackageKeys, ct);

        // Safely delete raw-scan folder prefix derived from manifest_key (e.g. "PHONG_01/Batch_200_trang/")
        int delRaw = 0;
        var rawPrefix = ExtractDirectoryPrefix(res.ManifestKey);
        if (!string.IsNullOrWhiteSpace(rawPrefix))
        {
            delRaw = await storage.DeleteObjectsByPrefixAsync("raw", rawPrefix, ct);
        }

        await ClearRedisBatchKeysAsync(res.HosoCode, res.JobIds);

        logger.LogWarning(
            "Deleted batch {BatchId} (hoso={Hoso}, rawDel={DelRaw}, cleanDel={DelClean}, signedDel={DelSigned}, pkgDel={DelPkg}) by {Actor}",
            batchId, res.HosoCode, delRaw, delClean, delSigned, delPkg, actor);

        return Ok(new
        {
            batch_id = batchId,
            hoso_code = res.HosoCode,
            deleted_docs = res.AffectedDocs,
            deleted_raw_objects = delRaw,
            deleted_clean_objects = delClean,
            deleted_signed_objects = delSigned,
            deleted_package_objects = delPkg
        });
    }

    /// <summary>
    /// DANGER ZONE — Reset All system operational data (equivalent to reset-staging-data.ps1).
    /// Requires ADMIN role and exact confirmation text "RESET ALL".
    /// Preserves auth_users, auth_roles, tt05_field_definitions, tt05_lookup_catalogs &amp; worker heartbeats.
    /// </summary>
    [HttpPost("reset-all")]
    public async Task<IActionResult> ResetAllAsync([FromBody] ResetAllRequest request, CancellationToken ct)
    {
        if (!IsAdmin())
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Chỉ Quản trị hệ thống (ADMIN) mới được phép thực hiện Reset All." });

        if (!string.Equals(request?.ConfirmText?.Trim(), "RESET ALL", StringComparison.Ordinal))
            return BadRequest(new { error = "Vui lòng nhập chính xác chuỗi 'RESET ALL' để xác nhận xóa toàn bộ dữ liệu." });

        var actor = GetActorId();
        logger.LogWarning("DANGER: Full Reset All triggered by {Actor}", actor);

        // 1. Cancel any active jobs on MOD-03
        var activeJobs = await repository.GetAllActiveJobIdsAsync();
        foreach (var jid in activeJobs)
        {
            await TryCancelJobOnMod03Async(jid, "System Reset All", ct);
        }

        // 2. Truncate PostgreSQL operational tables (preserving Auth, RBAC, Field Schemas, Lookups)
        var truncatedTables = await repository.ResetAllSystemDataAsync();

        // 3. Purge RabbitMQ queues via MOD-03
        bool rabbitPurged = false;
        try
        {
            var client = httpClientFactory.CreateClient();
            var purgeUrl = $"{options.Value.Mod03BaseUrl.TrimEnd('/')}/api/v1/ops/dlq/purge-all";
            using var resp = await client.PostAsync(purgeUrl, null, ct);
            rabbitPurged = resp.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Non-fatal: failed purging RabbitMQ queues via MOD-03 during Reset All");
        }

        // 4. Clear Redis cancel flags & HoSo locks (preserving worker heartbeats & configs)
        int redisCleared = await ClearAllOperationalRedisKeysAsync();

        // 5. Purge all 4 RustFS buckets
        var delRaw = await storage.PurgeBucketAsync("raw", ct);
        var delClean = await storage.PurgeBucketAsync("clean", ct);
        var delSigned = await storage.PurgeBucketAsync("signed", ct);
        var delPkg = await storage.PurgeBucketAsync("packages", ct);

        return Ok(new
        {
            reset_all = true,
            truncated_tables = truncatedTables,
            rabbitmq_purged = rabbitPurged,
            redis_keys_cleared = redisCleared,
            rustfs_deleted = new
            {
                raw_scan = delRaw,
                pdfa_clean = delClean,
                signed = delSigned,
                packages = delPkg
            }
        });
    }

    private static string? ExtractDirectoryPrefix(string? manifestKey)
    {
        if (string.IsNullOrWhiteSpace(manifestKey)) return null;
        var norm = manifestKey.Trim().TrimStart('/');
        int slash = norm.LastIndexOf('/');
        if (slash <= 0) return null;
        return norm[..(slash + 1)];
    }

    private async Task CancelActiveJobsForBatchAsync(string batchId, string reason, CancellationToken ct)
    {
        var activeIds = await repository.GetActiveJobIdsForBatchAsync(batchId);
        foreach (var jid in activeIds)
        {
            await TryCancelJobOnMod03Async(jid, reason, ct);
        }
    }

    private async Task TryCancelJobOnMod03Async(string jobId, string reason, CancellationToken ct)
    {
        try
        {
            var client = httpClientFactory.CreateClient();
            var url = $"{options.Value.Mod03BaseUrl.TrimEnd('/')}/api/v1/jobs/{Uri.EscapeDataString(jobId)}/cancel";
            using var resp = await client.PostAsJsonAsync(url, new { reason, actor_id = GetActorId() }, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Non-fatal: failed calling MOD-03 cancel for job {JobId}", jobId);
        }
    }

    private async Task ClearRedisHoSoLockAsync(string hosoCode)
    {
        try
        {
            var db = redis.GetDatabase();
            await db.KeyDeleteAsync($"mod04:hoso:lock:{hosoCode}");
            await db.KeyDeleteAsync($"lock:hoso:{hosoCode}");
        }
        catch
        {
            // Non-fatal
        }
    }

    private async Task ClearRedisBatchKeysAsync(string hosoCode, IEnumerable<string> jobIds)
    {
        await ClearRedisHoSoLockAsync(hosoCode);
        try
        {
            var db = redis.GetDatabase();
            foreach (var jid in jobIds)
            {
                await db.KeyDeleteAsync($"mod02:job:{jid}:cancel");
            }
        }
        catch
        {
            // Non-fatal
        }
    }

    private async Task<int> ClearAllOperationalRedisKeysAsync()
    {
        int removed = 0;
        try
        {
            var db = redis.GetDatabase();
            foreach (var ep in redis.GetEndPoints())
            {
                var server = redis.GetServer(ep);
                if (!server.IsConnected) continue;
                foreach (var pattern in new[] { "mod02:job:*:cancel", "*hoso:lock*", "lock:hoso:*" })
                {
                    await foreach (var key in server.KeysAsync(pattern: pattern))
                    {
                        if (await db.KeyDeleteAsync(key)) removed++;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Non-fatal: failed scanning Redis keys during Reset All");
        }
        return removed;
    }
}

