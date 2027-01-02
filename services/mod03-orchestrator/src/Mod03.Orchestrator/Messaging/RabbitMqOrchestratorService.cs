using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Mod03.Orchestrator.Configuration;
using Mod03.Orchestrator.Contracts;
using RabbitMQ.Client;

namespace Mod03.Orchestrator.Messaging;

/// <summary>
/// Manages RabbitMQ topology, job publishing (high/normal/low), hot-reload control publishing,
/// queue depth telemetry, and safe DLQ peek/retry operations.
/// </summary>
public sealed class RabbitMqOrchestratorService : IDisposable
{
    private readonly OrchestratorOptions _options;
    private readonly ILogger<RabbitMqOrchestratorService> _logger;
    private readonly ConnectionFactory _factory;
    private readonly object _connLock = new();
    private IConnection? _connection;

    public RabbitMqOrchestratorService(
        IOptions<OrchestratorOptions> options,
        ILogger<RabbitMqOrchestratorService> logger)
    {
        _options = options.Value;
        _logger = logger;
        _factory = new ConnectionFactory
        {
            HostName = _options.RabbitMqHost,
            Port = _options.RabbitMqPort,
            UserName = _options.RabbitMqUser,
            Password = _options.RabbitMqPassword,
            VirtualHost = _options.RabbitMqVHost,
            AutomaticRecoveryEnabled = true,
            TopologyRecoveryEnabled = true,
            DispatchConsumersAsync = false
        };
    }

    public IConnection GetConnection()
    {
        lock (_connLock)
        {
            if (_connection is { IsOpen: true })
            {
                return _connection;
            }

            _connection?.Dispose();
            _connection = _factory.CreateConnection("mod03-orchestrator");
            using var ch = _connection.CreateModel();
            DeclareTopology(ch);
            _logger.LogInformation(
                "MOD-03 connected to RabbitMQ {Host}:{Port} vhost={VHost}",
                _options.RabbitMqHost, _options.RabbitMqPort, _options.RabbitMqVHost);
            return _connection;
        }
    }

    public void DeclareTopology(IModel ch)
    {
        ch.ExchangeDeclare(_options.ExchangeJobs, ExchangeType.Direct, durable: true, autoDelete: false);
        ch.ExchangeDeclare(_options.ExchangeDlx, ExchangeType.Direct, durable: true, autoDelete: false);
        ch.ExchangeDeclare(_options.ExchangeControl, ExchangeType.Topic, durable: true, autoDelete: false);
        ch.ExchangeDeclare(_options.ExchangeEvents, ExchangeType.Topic, durable: true, autoDelete: false);

        ch.QueueDeclare(
            _options.QueueDlq,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: new Dictionary<string, object> { ["x-message-ttl"] = _options.RabbitMqDlqTtlMs });
        ch.QueueBind(_options.QueueDlq, _options.ExchangeDlx, "dlq.ocr");

        var priorityArgs = new Dictionary<string, object>
        {
            ["x-max-priority"] = 10,
            ["x-dead-letter-exchange"] = _options.ExchangeDlx,
            ["x-dead-letter-routing-key"] = "dlq.ocr"
        };
        foreach (var (queueName, routingKey) in new[]
                 {
                     (_options.QueueHigh, "high"),
                     (_options.QueueNormal, "normal"),
                     (_options.QueueLow, "low")
                 })
        {
            ch.QueueDeclare(queueName, durable: true, exclusive: false, autoDelete: false, arguments: priorityArgs);
            ch.QueueBind(queueName, _options.ExchangeJobs, routingKey);
        }

        ch.QueueDeclare(_options.QueueResults, durable: true, exclusive: false, autoDelete: false);
        foreach (var rk in new[] { "ocr.job.completed", "ocr.job.cancelled", "ocr.job.failed", "ocr.job.progress" })
        {
            ch.QueueBind(_options.QueueResults, _options.ExchangeEvents, rk);
        }
    }

    public static string NormalizePriorityTier(string? tier) =>
        tier?.Trim().ToLowerInvariant() switch
        {
            "high" => "high",
            "low" => "low",
            _ => "normal"
        };

    public void PublishOcrJob(OcrJobInboundMessage message, string priorityTier)
    {
        var routingKey = NormalizePriorityTier(priorityTier);
        using var ch = GetConnection().CreateModel();
        var props = ch.CreateBasicProperties();
        props.ContentType = "application/json";
        props.DeliveryMode = 2;
        props.Priority = (byte)Math.Clamp(message.Priority, 0, 10);
        props.MessageId = message.JobId;
        if (!string.IsNullOrWhiteSpace(message.CorrelationId))
        {
            props.CorrelationId = message.CorrelationId;
        }

        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message, Mod03JsonDefaults.Options));
        ch.BasicPublish(_options.ExchangeJobs, routingKey, mandatory: false, basicProperties: props, body: body);
    }

    public void PublishWorkerConfig(string nodeId, WorkerConfigDto config)
    {
        using var ch = GetConnection().CreateModel();
        var props = ch.CreateBasicProperties();
        props.ContentType = "application/json";
        props.DeliveryMode = 2;

        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(config, Mod03JsonDefaults.Options));
        ch.BasicPublish(_options.ExchangeControl, $"worker.config.{nodeId}", mandatory: false, basicProperties: props, body: body);
    }

    public QueueDepthSummary GetQueueDepths()
    {
        using var ch = GetConnection().CreateModel();
        return new QueueDepthSummary
        {
            High = ch.MessageCount(_options.QueueHigh),
            Normal = ch.MessageCount(_options.QueueNormal),
            Low = ch.MessageCount(_options.QueueLow),
            Dlq = ch.MessageCount(_options.QueueDlq),
            Results = ch.MessageCount(_options.QueueResults)
        };
    }

    public Dictionary<string, uint> PurgeAllQueues()
    {
        var result = new Dictionary<string, uint>();
        using var ch = GetConnection().CreateModel();
        foreach (var q in new[]
                 {
                     _options.QueueHigh,
                     _options.QueueNormal,
                     _options.QueueLow,
                     _options.QueueDlq,
                     _options.QueueResults
                 })
        {
            try
            {
                result[q] = ch.QueuePurge(q);
            }
            catch
            {
                result[q] = 0;
            }
        }
        return result;
    }

    /// <summary>
    /// Non-destructively peeks up to <paramref name="limit"/> messages from ocr.queue.dlq (NACK + requeue).
    /// </summary>
    public IReadOnlyList<DlqMessagePreview> PeekDlqMessages(int limit = 20)
    {
        limit = Math.Clamp(limit, 1, 100);
        var items = new List<DlqMessagePreview>();
        var deliveryTags = new List<ulong>();

        using var ch = GetConnection().CreateModel();
        for (int i = 0; i < limit; i++)
        {
            var res = ch.BasicGet(_options.QueueDlq, autoAck: false);
            if (res is null)
            {
                break;
            }

            deliveryTags.Add(res.DeliveryTag);
            var rawText = Encoding.UTF8.GetString(res.Body.ToArray());
            JsonElement parsed;
            string? jobId = null;
            string? batchId = null;
            try
            {
                using var doc = JsonDocument.Parse(rawText);
                parsed = doc.RootElement.Clone();
                if (parsed.TryGetProperty("job_id", out var j)) jobId = j.GetString();
                if (parsed.TryGetProperty("batch_id", out var b)) batchId = b.GetString();
            }
            catch
            {
                parsed = JsonSerializer.SerializeToElement(rawText);
            }

            items.Add(new DlqMessagePreview
            {
                JobId = jobId,
                BatchId = batchId,
                ErrorCode = ReadHeaderString(res.BasicProperties?.Headers, "x-error-code"),
                ErrorMessage = ReadHeaderString(res.BasicProperties?.Headers, "x-error-message"),
                FailedNodeId = ReadHeaderString(res.BasicProperties?.Headers, "x-failed-node-id"),
                RawPayload = parsed
            });
        }

        // Requeue all peeked messages so DLQ remains intact
        for (int i = deliveryTags.Count - 1; i >= 0; i--)
        {
            ch.BasicNack(deliveryTags[i], multiple: false, requeue: true);
        }

        return items;
    }

    public int ReplayDlqMessages(int maxMessages, string targetPriorityTier)
    {
        maxMessages = Math.Clamp(maxMessages, 1, 200);
        var routingKey = NormalizePriorityTier(targetPriorityTier);
        int replayed = 0;

        using var ch = GetConnection().CreateModel();
        for (int i = 0; i < maxMessages; i++)
        {
            var res = ch.BasicGet(_options.QueueDlq, autoAck: false);
            if (res is null)
            {
                break;
            }

            var props = ch.CreateBasicProperties();
            props.ContentType = "application/json";
            props.DeliveryMode = 2;
            props.Priority = res.BasicProperties?.Priority ?? 5;

            ch.BasicPublish(_options.ExchangeJobs, routingKey, mandatory: false, basicProperties: props, body: res.Body);
            ch.BasicAck(res.DeliveryTag, multiple: false);
            replayed++;
        }

        return replayed;
    }

    private static string? ReadHeaderString(IDictionary<string, object>? headers, string key)
    {
        if (headers is null || !headers.TryGetValue(key, out var val) || val is null)
        {
            return null;
        }
        return val is byte[] bytes ? Encoding.UTF8.GetString(bytes) : val.ToString();
    }

    public void Dispose()
    {
        lock (_connLock)
        {
            _connection?.Dispose();
            _connection = null;
        }
    }
}

