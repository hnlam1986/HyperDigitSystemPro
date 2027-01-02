using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Mod03.Orchestrator.Configuration;
using Mod03.Orchestrator.Contracts;
using Mod03.Orchestrator.Data;
using Mod03.Orchestrator.Messaging;
using Mod03.Orchestrator.Services;

namespace Mod03.Orchestrator.Controllers;

[ApiController]
[Route("api/v1/ops")]
public sealed class WorkersOpsController(
    RedisWorkerStateService redisState,
    RabbitMqOrchestratorService rabbitMq,
    OrchestratorRepository repository,
    IOptions<OrchestratorOptions> options,
    ILogger<WorkersOpsController> logger) : ControllerBase
{
    /// <summary>
    /// SRS 5.8.2: Returns live worker nodes with cgroup v2 / host capabilities &amp; runtime metrics from Redis.
    /// </summary>
    [HttpGet("workers/health")]
    public async Task<IActionResult> GetWorkersHealthAsync()
    {
        var workers = await redisState.ListActiveWorkersAsync();
        return Ok(new
        {
            timestamp = DateTimeOffset.UtcNow,
            online_count = workers.Count,
            workers
        });
    }

    /// <summary>
    /// SRS 5.8.1 &amp; 5.8.2: Hot-reload worker resource config with strict HTTP 422 validation
    /// against live cgroup v2 / host capabilities, PostgreSQL audit logging, and Redis + RabbitMQ control broadcast.
    /// </summary>
    [HttpPut("workers/{nodeId}/config")]
    public async Task<IActionResult> UpdateWorkerConfigAsync(string nodeId, [FromBody] WorkerConfigDto request)
    {
        var heartbeat = await redisState.GetWorkerHeartbeatAsync(nodeId);
        var validation = WorkerConfigValidator.Validate(
            request,
            heartbeat?.Capabilities,
            options.Value.EstimatedRamPerProcessGb);

        if (!validation.IsValid)
        {
            return UnprocessableEntity(new
            {
                error = "Cấu hình phân tải vượt trần phần cứng/cgroup v2 hoặc không hợp lệ.",
                node_id = nodeId,
                errors = validation.Errors,
                capabilities = heartbeat?.Capabilities
            });
        }

        var actorId = request.UpdatedBy ?? Request.Headers["X-Actor-Id"].FirstOrDefault() ?? "ops-admin";
        var actorIp = HttpContext.Connection.RemoteIpAddress?.ToString();

        int nextVersion = await repository.SaveWorkerConfigAsync(
            nodeId, request, heartbeat?.Capabilities, actorId, actorIp);

        var appliedConfig = new WorkerConfigDto
        {
            MaxProcesses = request.MaxProcesses,
            CpuCoresAffinity = request.CpuCoresAffinity.Trim(),
            QueuePrefetch = request.QueuePrefetch,
            ScheduleWindow = request.ScheduleWindow.Trim(),
            AcceptNewJobs = request.AcceptNewJobs,
            GpuMaxConcurrent = request.GpuMaxConcurrent,
            HybridCpuSlots = request.HybridCpuSlots,
            GpuMaxTempC = request.GpuMaxTempC,
            CpuOcrMaxPercent = request.CpuOcrMaxPercent,
            RecBatchSize = request.RecBatchSize,
            ConfigVersion = nextVersion,
            UpdatedBy = actorId,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        await redisState.SetWorkerConfigAsync(nodeId, appliedConfig);
        rabbitMq.PublishWorkerConfig(nodeId, appliedConfig);

        logger.LogInformation(
            "Published hot-reload config v{Version} for node {NodeId} (procs={Procs}, cores={Cores}) by {Actor}",
            nextVersion, nodeId, appliedConfig.MaxProcesses, appliedConfig.CpuCoresAffinity, actorId);

        return Ok(new
        {
            node_id = nodeId,
            apply_status = heartbeat is null ? "PENDING_APPLY_OFFLINE" : "DISPATCHED",
            config = appliedConfig,
            warnings = validation.Warnings
        });
    }

    /// <summary>
    /// SRS 5.8: Pipeline stage summary combining PostgreSQL view `v_ops_pipeline_stage_summary`,
    /// RabbitMQ queue depths, and live worker count.
    /// </summary>
    [HttpGet("pipeline-summary")]
    public async Task<IActionResult> GetPipelineSummaryAsync()
    {
        var summary = await repository.GetPipelineSummaryAsync();
        var queues = rabbitMq.GetQueueDepths();
        var workers = await redisState.ListActiveWorkersAsync();

        return Ok(new
        {
            timestamp = DateTimeOffset.UtcNow,
            pipeline = summary,
            queues,
            active_workers = workers.Count
        });
    }
}

