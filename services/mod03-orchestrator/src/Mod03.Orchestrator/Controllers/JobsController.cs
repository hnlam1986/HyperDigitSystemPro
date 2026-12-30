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

    /// <summary>
    /// UC-03.1: Receive enqueue request from MOD-01 after uploading raw-scan + manifest.json.
    /// Idempotent by `idempotency_key`.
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

        var existing = await repository.GetByIdempotencyKeyAsync(request.IdempotencyKey);
        if (existing is not null)
        {
            return Ok(new
            {
                deduplicated = true,
                job_id = existing.JobId,
                status = existing.Status,
                batch_id = existing.BatchId,
                priority_tier = existing.PriorityTier
            });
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

        var inbound = new OcrJobInboundMessage
        {
            JobId = jobId,
            BatchId = request.BatchId.Trim(),
            PhongCode = request.PhongCode.Trim(),
            HosoCode = request.HosoCode.Trim(),
            ManifestKey = request.ManifestKey.Trim(),
            IdempotencyKey = request.IdempotencyKey.Trim(),
            Languages = languages,
            DpiMode = dpiMode,
            TargetMaxKb = targetMaxKb,
            NodeAffinity = string.IsNullOrWhiteSpace(request.NodeAffinity) ? null : request.NodeAffinity.Trim(),
            Priority = priority,
            CallbackUrl = string.IsNullOrWhiteSpace(request.CallbackUrl) ? null : request.CallbackUrl.Trim(),
            CorrelationId = string.IsNullOrWhiteSpace(request.CorrelationId) ? null : request.CorrelationId.Trim()
        };

        var actorId = Request.Headers["X-Actor-Id"].FirstOrDefault() ?? "mod01-scan";
        var actorIp = HttpContext.Connection.RemoteIpAddress?.ToString();

        await repository.InsertQueuedJobAsync(inbound, priorityTier, actorId, actorIp);
        rabbitMq.PublishOcrJob(inbound, priorityTier);

        logger.LogInformation(
            "Enqueued OCR job {JobId} batch={BatchId} tier={Tier} manifest={Manifest}",
            jobId, inbound.BatchId, priorityTier, inbound.ManifestKey);

        return Accepted(new
        {
            deduplicated = false,
            job_id = jobId,
            batch_id = inbound.BatchId,
            priority_tier = priorityTier,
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

