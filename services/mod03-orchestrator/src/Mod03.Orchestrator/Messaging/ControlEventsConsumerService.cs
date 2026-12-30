using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Mod03.Orchestrator.Configuration;
using Mod03.Orchestrator.Data;
using Mod03.Orchestrator.Hubs;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Mod03.Orchestrator.Messaging;

/// <summary>
/// Consumes `worker.ack.*` and `worker.alert.*` from `ops.control.topic`,
/// updates `worker_configs.apply_status` in PostgreSQL, and forwards real-time alerts to MOD-08 via SignalR.
/// </summary>
public sealed class ControlEventsConsumerService(
    RabbitMqOrchestratorService rabbitMq,
    OrchestratorRepository repository,
    IHubContext<DigitizationOpsHub> hubContext,
    IOptions<OrchestratorOptions> options,
    ILogger<ControlEventsConsumerService> logger) : BackgroundService
{
    private const string ControlEventsQueue = "mod03.ops.control.events";
    private readonly OrchestratorOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var channel = rabbitMq.GetConnection().CreateModel();
                channel.QueueDeclare(ControlEventsQueue, durable: true, exclusive: false, autoDelete: false);
                channel.QueueBind(ControlEventsQueue, _options.ExchangeControl, "worker.ack.*");
                channel.QueueBind(ControlEventsQueue, _options.ExchangeControl, "worker.alert.*");
                channel.BasicQos(0, 10, false);

                var consumer = new EventingBasicConsumer(channel);
                consumer.Received += (_, ea) =>
                {
                    try
                    {
                        var rk = ea.RoutingKey;
                        var json = Encoding.UTF8.GetString(ea.Body.ToArray());
                        using var doc = JsonDocument.Parse(json);
                        var root = doc.RootElement.Clone();

                        var nodeId = root.TryGetProperty("node_id", out var n) ? n.GetString() : null;
                        if (rk.StartsWith("worker.ack.", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(nodeId))
                        {
                            var status = root.TryGetProperty("status", out var s) ? s.GetString() ?? "APPLIED" : "APPLIED";
                            repository.UpdateWorkerApplyStatusAsync(nodeId, status).GetAwaiter().GetResult();
                        }

                        hubContext.Clients.All.SendAsync("WorkerControlEvent", new
                        {
                            routing_key = rk,
                            payload = root
                        }, stoppingToken).GetAwaiter().GetResult();

                        channel.BasicAck(ea.DeliveryTag, multiple: false);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Error processing control event {RoutingKey}", ea.RoutingKey);
                        channel.BasicAck(ea.DeliveryTag, multiple: false);
                    }
                };

                channel.BasicConsume(queue: ControlEventsQueue, autoAck: false, consumer: consumer);
                logger.LogInformation("ControlEventsConsumerService listening on {Queue}", ControlEventsQueue);

                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "ControlEventsConsumerService disconnected; retrying in 5s...");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }
}

