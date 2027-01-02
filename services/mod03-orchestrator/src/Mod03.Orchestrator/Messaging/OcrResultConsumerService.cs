using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Mod03.Orchestrator.Configuration;
using Mod03.Orchestrator.Contracts;
using Mod03.Orchestrator.Data;
using Mod03.Orchestrator.Hubs;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Mod03.Orchestrator.Messaging;

/// <summary>
/// Consumes lightweight job completion/failure/cancellation events from RabbitMQ `ocr.results`,
/// updates PostgreSQL state machine &amp; `ocr_documents`, and broadcasts to SignalR `/hubs/digitization-ops`.
/// </summary>
public sealed class OcrResultConsumerService(
    RabbitMqOrchestratorService rabbitMq,
    OrchestratorRepository repository,
    IHubContext<DigitizationOpsHub> hubContext,
    IOptions<OrchestratorOptions> options,
    ILogger<OcrResultConsumerService> logger) : BackgroundService
{
    private readonly OrchestratorOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var channel = rabbitMq.GetConnection().CreateModel();
                channel.BasicQos(prefetchSize: 0, prefetchCount: 10, global: false);

                var consumer = new EventingBasicConsumer(channel);
                consumer.Received += (_, ea) =>
                {
                    try
                    {
                        var json = Encoding.UTF8.GetString(ea.Body.ToArray());
                        var evt = JsonSerializer.Deserialize<OcrJobResultEvent>(json, Mod03JsonDefaults.Options);
                        if (evt is null)
                        {
                            channel.BasicAck(ea.DeliveryTag, multiple: false);
                            return;
                        }

                        if (string.Equals(evt.Status, "PROCESSING", StringComparison.OrdinalIgnoreCase))
                        {
                            repository.UpdateJobProgressAsync(evt).GetAwaiter().GetResult();
                            hubContext.Clients.All.SendAsync("JobProgressUpdated", evt, stoppingToken)
                                .GetAwaiter().GetResult();
                            channel.BasicAck(ea.DeliveryTag, multiple: false);
                            return;
                        }

                        repository.ApplyJobResultAsync(evt).GetAwaiter().GetResult();
                        hubContext.Clients.All.SendAsync("JobResultUpdated", evt, stoppingToken)
                            .GetAwaiter().GetResult();

                        logger.LogInformation(
                            "Processed ocr.results job={JobId} status={Status} docs={Docs}",
                            evt.JobId, evt.Status, evt.Documents.Count);
                        channel.BasicAck(ea.DeliveryTag, multiple: false);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Error processing ocr.results message; requeuing.");
                        channel.BasicNack(ea.DeliveryTag, multiple: false, requeue: true);
                    }
                };

                channel.BasicConsume(queue: _options.QueueResults, autoAck: false, consumer: consumer);
                logger.LogInformation("OcrResultConsumerService listening on queue {Queue}", _options.QueueResults);

                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "OcrResultConsumerService disconnected; retrying in 5s...");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }
}

