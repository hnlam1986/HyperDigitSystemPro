using Microsoft.AspNetCore.Mvc;
using Mod03.Orchestrator.Contracts;
using Mod03.Orchestrator.Data;
using Mod03.Orchestrator.Messaging;

namespace Mod03.Orchestrator.Controllers;

[ApiController]
[Route("api/v1/ops/dlq")]
public sealed class DlqController(
    RabbitMqOrchestratorService rabbitMq,
    OrchestratorRepository repository,
    ILogger<DlqController> logger) : ControllerBase
{
    /// <summary>
    /// Non-destructively inspect messages currently in `ocr.queue.dlq`.
    /// </summary>
    [HttpGet]
    public IActionResult PeekAsync([FromQuery] int limit = 20)
    {
        var items = rabbitMq.PeekDlqMessages(limit);
        return Ok(new { count = items.Count, items });
    }

    /// <summary>
    /// UC-03.3: Replay failed messages from `ocr.queue.dlq` back into `ocr.jobs.direct`.
    /// </summary>
    [HttpPost("retry")]
    public async Task<IActionResult> RetryAsync([FromBody] RetryDlqRequest? request)
    {
        var maxMessages = request?.MaxMessages ?? 10;
        var tier = RabbitMqOrchestratorService.NormalizePriorityTier(request?.TargetPriorityTier);
        var actorId = request?.ActorId ?? Request.Headers["X-Actor-Id"].FirstOrDefault() ?? "ops-admin";
        var actorIp = HttpContext.Connection.RemoteIpAddress?.ToString();

        int replayed = rabbitMq.ReplayDlqMessages(maxMessages, tier);
        await repository.RecordAuditAsync(
            "dlq", "ocr.queue.dlq", "RETRY_DLQ", actorId, actorIp,
            new { replayed, target_priority_tier = tier });

        logger.LogInformation("Replayed {Count} DLQ messages to tier={Tier} by {Actor}", replayed, tier, actorId);
        return Ok(new { replayed, target_priority_tier = tier });
    }

    /// <summary>
    /// Purge all OCR queues (high/normal/low/dlq/results) during a full system Reset All.
    /// </summary>
    [HttpPost("purge-all")]
    public IActionResult PurgeAllQueues()
    {
        var purged = rabbitMq.PurgeAllQueues();
        logger.LogWarning("Purged all RabbitMQ OCR queues via ops/dlq/purge-all: {@Purged}", purged);
        return Ok(new { purged });
    }
}

