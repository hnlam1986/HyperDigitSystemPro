using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Mod03.Orchestrator.Configuration;
using Mod03.Orchestrator.Data;
using Mod03.Orchestrator.Hubs;
using Mod03.Orchestrator.Messaging;

namespace Mod03.Orchestrator.Services;

/// <summary>
/// Periodically broadcasts throttled (5-10s) pipeline metrics, queue depths, and worker health
/// to MOD-08 Dashboard clients connected to `/hubs/digitization-ops`.
/// </summary>
public sealed class TelemetryBroadcasterService(
    OrchestratorRepository repository,
    RabbitMqOrchestratorService rabbitMq,
    RedisWorkerStateService redisState,
    IHubContext<DigitizationOpsHub> hubContext,
    IOptions<OrchestratorOptions> options,
    ILogger<TelemetryBroadcasterService> logger) : BackgroundService
{
    private readonly OrchestratorOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Clamp(_options.TelemetryIntervalSeconds, 3, 60));
        using var timer = new PeriodicTimer(interval);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var summary = await repository.GetPipelineSummaryAsync();
                var queues = rabbitMq.GetQueueDepths();
                var workers = await redisState.ListActiveWorkersAsync();

                await hubContext.Clients.All.SendAsync("StageMetricsUpdated", new
                {
                    timestamp = DateTimeOffset.UtcNow,
                    pipeline = summary,
                    queues,
                    active_workers = workers.Count,
                    workers
                }, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Telemetry broadcast skipped this tick.");
            }
        }
    }
}

