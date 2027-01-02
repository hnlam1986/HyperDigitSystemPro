using Microsoft.AspNetCore.Mvc;
using Mod03.Orchestrator.Contracts;
using Mod03.Orchestrator.Data;
using Mod03.Orchestrator.Messaging;
using Mod03.Orchestrator.Services;

namespace Mod03.Orchestrator.Controllers;

[ApiController]
[Route("api/v1/jobs")]
public sealed class JobsController(
    OrchestratorRepository repository,
    RabbitMqOrchestratorService rabbitMq,
    RedisWorkerStateService redisState,
    ILogger<JobsController> logger) : ControllerBase
{
    private static readonly HashSet<string> AllowedLanguages = ["vi", "en", "fr", "ru"];
    private static readonly HashSet<string> AllowedDpiModes = ["ADMIN_200", "ADMIN_300", "MAP_300"];
    private static readonly HashSet<string> AllowedSyncModes = ["NEW", "APPEND", "REPLACE_DOC", "REPLACE_BATCH", "SMART_SYNC"];

    /// <summary>
    /// Pre-check before MOD-01 exports raw-scan &amp; uploads to S3:
    /// reports existing job status, document workflow counts, allowed sync modes, and document page ranges.
    /// </summary>
    [HttpGet("batch-sync-check")]
    public async Task<IActionResult> CheckBatchSyncAsync(
        [FromQuery(Name = "batch_id")] string? batchId = null,
        [FromQuery(Name = "hoso_code")] string? hosoCode = null)
    {
        if (string.IsNullOrWhiteSpace(batchId) && string.IsNullOrWhiteSpace(hosoCode))
        {
            return BadRequest(new { error = "Cần truyền ít nhất batch_id hoặc hoso_code." });
        }

        var status = await repository.GetBatchSyncCheckAsync(batchId, hosoCode);
        return Ok(status);
    }

    /// <summary>
    /// UC-03.1: Receive enqueue request from MOD-01 after uploading raw-scan + manifest.json.
    /// Supports sync_mode = NEW | APPEND | REPLACE_DOC | REPLACE_BATCH. Idempotent by `idempotency_key`.
    /// </summary>
    [HttpPost("enqueue")]
    public async Task<IActionResult> EnqueueAsync([FromBody] EnqueueJobRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.BatchId)
            || string.IsNullOrWhiteSpace(request.PhongCode)
            || string.IsNullOrWhiteSpace(request.HosoCode)
            || string.IsNullOrWhiteSpace(request.ManifestKey)
            || string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            return BadRequest(new { error = "Thiếu trường bắt buộc (batch_id, phong_code, hoso_code, manifest_key, idempotency_key)." });
        }

        var syncMode = string.IsNullOrWhiteSpace(request.SyncMode)
            ? "NEW"
            : request.SyncMode.Trim().ToUpperInvariant();
        if (!AllowedSyncModes.Contains(syncMode))
        {
            return BadRequest(new { error = $"sync_mode '{request.SyncMode}' không hợp lệ (chỉ nhận NEW, APPEND, REPLACE_DOC, REPLACE_BATCH, SMART_SYNC)." });
        }

        var existing = await repository.GetByIdempotencyKeyAsync(request.IdempotencyKey);
        if (existing is not null && existing.Status is not ("SUPERSEDED" or "RESET"))
        {
            return Ok(new
            {
                deduplicated = true,
                job_id = existing.JobId,
                status = existing.Status,
                batch_id = existing.BatchId,
                priority_tier = existing.PriorityTier,
                sync_mode = syncMode
            });
        }

        var batchId = request.BatchId.Trim();
        var phongCode = request.PhongCode.Trim();
        var hosoCode = request.HosoCode.Trim();
        var actorId = Request.Headers["X-Actor-Id"].FirstOrDefault() ?? "mod01-scan";
        var actorIp = HttpContext.Connection.RemoteIpAddress?.ToString();

        var check = await repository.GetBatchSyncCheckAsync(batchId, hosoCode);
        if (!string.IsNullOrWhiteSpace(check.BlockedReason))
        {
            return Conflict(new { error = check.BlockedReason });
        }

        int docSeqOffset = 0;
        var replaceTargets = new List<ReplaceDocTargetDto>();
        var appendPages = new List<int>();

        if (syncMode == "NEW" && check.TotalDocs > 0)
        {
            return Conflict(new
            {
                error = $"Hồ sơ '{hosoCode}' đã tồn tại trên hệ thống ({check.TotalDocs} văn bản). Vui lòng dùng chế độ SMART_SYNC, APPEND, REPLACE_DOC hoặc REPLACE_BATCH."
            });
        }
        else if (syncMode == "APPEND")
        {
            docSeqOffset = await repository.GetMaxDocSeqAsync(hosoCode);
        }
        else if (syncMode == "REPLACE_DOC")
        {
            if (request.ReplaceDocumentIds is null || request.ReplaceDocumentIds.Count == 0)
            {
                return BadRequest(new { error = "Chế độ REPLACE_DOC bắt buộc truyền danh sách replace_document_ids." });
            }
            var (targets, err) = await repository.ResolveReplaceTargetsAsync(hosoCode, request.ReplaceDocumentIds);
            if (err is not null)
            {
                return Conflict(new { error = err });
            }
            replaceTargets = targets;
        }
        else if (syncMode == "SMART_SYNC")
        {
            appendPages = (request.AppendPages ?? [])
                .Where(p => p >= 1)
                .Distinct()
                .OrderBy(p => p)
                .ToList();

            var (targets, shiftedCount, deletedCount, err) = await repository.PrepareSmartSyncAsync(
                batchId,
                hosoCode,
                request.SmartReplaceDocs,
                request.ShiftedDocs,
                request.DeletedDocumentIds,
                actorId,
                actorIp);

            if (err is not null)
            {
                return Conflict(new { error = err });
            }

            replaceTargets = targets;
            if (appendPages.Count > 0)
            {
                docSeqOffset = await repository.GetMaxDocSeqAsync(hosoCode);
            }

            // If user only deleted entire doc(s) or shifted pages (zero OCR needed), complete immediately
            if (replaceTargets.Count == 0 && appendPages.Count == 0)
            {
                logger.LogInformation(
                    "SMART_SYNC completed synchronously for batch={BatchId} hoso={Hoso} (shifted={Shifted}, deleted={Deleted})",
                    batchId, hosoCode, shiftedCount, deletedCount);
                return Ok(new
                {
                    deduplicated = false,
                    job_id = $"smart-{Guid.NewGuid():N}"[..16],
                    batch_id = batchId,
                    priority_tier = "normal",
                    sync_mode = syncMode,
                    status = "COMPLETED",
                    shifted_count = shiftedCount,
                    deleted_count = deletedCount,
                    replace_target_count = 0,
                    append_page_count = 0
                });
            }
        }
        else if (syncMode == "REPLACE_BATCH")
        {
            var (prepOk, prepErr) = await repository.PrepareReplaceBatchAsync(batchId, hosoCode, actorId, actorIp);
            if (!prepOk)
            {
                return Conflict(new { error = prepErr });
            }
            await redisState.ClearHoSoLockAsync(hosoCode);
        }

        var languages = (request.Languages is { Count: > 0 } ? request.Languages : ["vi", "en"])
            .Where(l => AllowedLanguages.Contains(l))
            .Distinct()
            .ToList();
        if (languages.Count == 0)
        {
            languages = ["vi", "en"];
        }

        var dpiMode = !string.IsNullOrWhiteSpace(request.DpiMode) && AllowedDpiModes.Contains(request.DpiMode)
            ? request.DpiMode
            : "ADMIN_300";
        var priorityTier = RabbitMqOrchestratorService.NormalizePriorityTier(request.PriorityTier);
        var priority = Math.Clamp(request.Priority ?? 5, 0, 10);
        var targetMaxKb = Math.Max(50, request.TargetMaxKb ?? 200);
        var jobId = $"job-{Guid.NewGuid():N}"[..16];

        // Ensure unique idempotency_key if an older SUPERSEDED/RESET row held the exact same key
        var effectiveIdempotencyKey = existing is not null
            ? $"{request.IdempotencyKey.Trim()}::{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}"
            : request.IdempotencyKey.Trim();

        var inbound = new OcrJobInboundMessage
        {
            JobId = jobId,
            BatchId = batchId,
            PhongCode = phongCode,
            HosoCode = hosoCode,
            ManifestKey = request.ManifestKey.Trim(),
            IdempotencyKey = effectiveIdempotencyKey,
            Languages = languages,
            DpiMode = dpiMode,
            TargetMaxKb = targetMaxKb,
            NodeAffinity = string.IsNullOrWhiteSpace(request.NodeAffinity) ? null : request.NodeAffinity.Trim(),
            Priority = priority,
            CallbackUrl = string.IsNullOrWhiteSpace(request.CallbackUrl) ? null : request.CallbackUrl.Trim(),
            CorrelationId = string.IsNullOrWhiteSpace(request.CorrelationId) ? null : request.CorrelationId.Trim(),
            SyncMode = syncMode,
            DocSeqOffset = docSeqOffset,
            ReplaceTargets = replaceTargets,
            AppendPages = appendPages
        };

        await repository.InsertQueuedJobAsync(inbound, priorityTier, actorId, actorIp);
        rabbitMq.PublishOcrJob(inbound, priorityTier);

        logger.LogInformation(
            "Enqueued OCR job {JobId} batch={BatchId} mode={Mode} offset={Offset} targets={Targets} appendPages={AppendPages} tier={Tier} manifest={Manifest}",
            jobId, inbound.BatchId, syncMode, docSeqOffset, replaceTargets.Count, appendPages.Count, priorityTier, inbound.ManifestKey);

        return Accepted(new
        {
            deduplicated = false,
            job_id = jobId,
            batch_id = inbound.BatchId,
            priority_tier = priorityTier,
            sync_mode = syncMode,
            doc_seq_offset = docSeqOffset,
            replace_target_count = replaceTargets.Count,
            append_page_count = appendPages.Count,
            status = "QUEUED"
        });
    }

    [HttpGet]
    public async Task<IActionResult> ListAsync([FromQuery] string? status = null, [FromQuery] int limit = 50)
    {
        var jobs = await repository.ListJobsAsync(status, limit);
        return Ok(jobs);
    }

    [HttpGet("{jobId}")]
    public async Task<IActionResult> GetByIdAsync(string jobId)
    {
        var job = await repository.GetByJobIdAsync(jobId);
        return job is null ? NotFound(new { error = $"Không tìm thấy job '{jobId}'." }) : Ok(job);
    }

    /// <summary>
    /// UC-03.3: Safe job cancellation — writes Redis flag `mod02:job:{job_id}:cancel`
    /// checked by MOD-02 before every page so partial uploads &amp; NVMe scratch are rolled back cleanly.
    /// </summary>
    [HttpPost("{jobId}/cancel")]
    public async Task<IActionResult> CancelAsync(string jobId, [FromBody] CancelJobRequest? request)
    {
        var job = await repository.GetByJobIdAsync(jobId);
        if (job is null)
        {
            return NotFound(new { error = $"Không tìm thấy job '{jobId}'." });
        }

        if (job.Status is "COMPLETED" or "CANCELLED")
        {
            return Conflict(new { error = $"Job '{jobId}' đã ở trạng thái kết thúc ({job.Status})." });
        }

        var reason = string.IsNullOrWhiteSpace(request?.Reason) ? "Cancelled by operator" : request.Reason.Trim();
        var actorId = request?.ActorId ?? Request.Headers["X-Actor-Id"].FirstOrDefault() ?? "ops-admin";
        var actorIp = HttpContext.Connection.RemoteIpAddress?.ToString();

        await redisState.SetJobCancelFlagAsync(jobId, reason, actorId);
        await repository.MarkCancelRequestedAsync(jobId, reason, actorId, actorIp);

        logger.LogInformation("Cancel requested for job {JobId} by {Actor}", jobId, actorId);
        return Accepted(new { job_id = jobId, status = "CANCEL_REQUESTED", reason });
    }
}

