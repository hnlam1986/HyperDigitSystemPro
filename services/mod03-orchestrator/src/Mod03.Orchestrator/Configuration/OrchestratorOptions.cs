namespace Mod03.Orchestrator.Configuration;

public sealed class OrchestratorOptions
{
    public string PostgresConnectionString { get; set; } =
        "Host=10.10.10.7;Port=5432;Database=hyperdigit;Username=postgres;Password=CHANGE_ME";

    public string RabbitMqHost { get; set; } = "10.10.10.7";
    public int RabbitMqPort { get; set; } = 5672;
    public string RabbitMqUser { get; set; } = "admin";
    public string RabbitMqPassword { get; set; } = "CHANGE_ME";
    public string RabbitMqVHost { get; set; } = "/hyperbpo";
    public int RabbitMqDlqTtlMs { get; set; } = 604_800_000;

    public string ExchangeJobs { get; set; } = "ocr.jobs.direct";
    public string ExchangeDlx { get; set; } = "ocr.jobs.dlx";
    public string ExchangeControl { get; set; } = "ops.control.topic";
    public string ExchangeEvents { get; set; } = "ops.events.topic";

    public string QueueHigh { get; set; } = "ocr.queue.high";
    public string QueueNormal { get; set; } = "ocr.queue.normal";
    public string QueueLow { get; set; } = "ocr.queue.low";
    public string QueueDlq { get; set; } = "ocr.queue.dlq";
    public string QueueResults { get; set; } = "ocr.results";

    public string RedisHost { get; set; } = "10.10.10.7";
    public int RedisPort { get; set; } = 6379;
    public string? RedisPassword { get; set; }
    public int RedisDb { get; set; } = 0;

    public int TelemetryIntervalSeconds { get; set; } = 5;
    public double EstimatedRamPerProcessGb { get; set; } = 3.0;
    public int CancelFlagTtlSeconds { get; set; } = 86_400;

    public string BuildRedisConnectionString()
    {
        var parts = new List<string>
        {
            $"{RedisHost}:{RedisPort}",
            $"defaultDatabase={RedisDb}",
            "abortConnect=false"
        };
        if (!string.IsNullOrWhiteSpace(RedisPassword))
        {
            parts.Add($"password={RedisPassword}");
        }
        return string.Join(",", parts);
    }
}

