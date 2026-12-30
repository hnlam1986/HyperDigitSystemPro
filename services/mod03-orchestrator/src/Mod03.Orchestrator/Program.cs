using Mod03.Orchestrator.Configuration;
using Mod03.Orchestrator.Data;
using Mod03.Orchestrator.Hubs;
using Mod03.Orchestrator.Messaging;
using Mod03.Orchestrator.Services;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<OrchestratorOptions>(opts =>
{
    builder.Configuration.GetSection("Orchestrator").Bind(opts);

    // Environment variable overrides matching SRS v3.3 / Staging ubuntusrv conventions
    if (Environment.GetEnvironmentVariable("POSTGRES_CONNECTION_STRING") is { Length: > 0 } pgConn)
        opts.PostgresConnectionString = pgConn;
    if (Environment.GetEnvironmentVariable("RABBITMQ_HOST") is { Length: > 0 } rmqHost)
        opts.RabbitMqHost = rmqHost;
    if (int.TryParse(Environment.GetEnvironmentVariable("RABBITMQ_PORT"), out int rmqPort))
        opts.RabbitMqPort = rmqPort;
    if (Environment.GetEnvironmentVariable("RABBITMQ_USER") is { Length: > 0 } rmqUser)
        opts.RabbitMqUser = rmqUser;
    if (Environment.GetEnvironmentVariable("RABBITMQ_PASSWORD") is { Length: > 0 } rmqPass)
        opts.RabbitMqPassword = rmqPass;
    if (Environment.GetEnvironmentVariable("RABBITMQ_VHOST") is { Length: > 0 } rmqVhost)
        opts.RabbitMqVHost = rmqVhost;
    if (Environment.GetEnvironmentVariable("REDIS_HOST") is { Length: > 0 } redisHost)
        opts.RedisHost = redisHost;
    if (int.TryParse(Environment.GetEnvironmentVariable("REDIS_PORT"), out int redisPort))
        opts.RedisPort = redisPort;
    if (Environment.GetEnvironmentVariable("REDIS_PASSWORD") is { Length: > 0 } redisPass)
        opts.RedisPassword = redisPass;
    if (int.TryParse(Environment.GetEnvironmentVariable("REDIS_DB"), out int redisDb))
        opts.RedisDb = redisDb;
    if (int.TryParse(Environment.GetEnvironmentVariable("TELEMETRY_INTERVAL_SECONDS"), out int telSec))
        opts.TelemetryIntervalSeconds = telSec;
});

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddSignalR();
builder.Services.AddCors(cors =>
{
    cors.AddDefaultPolicy(policy =>
        policy.SetIsOriginAllowed(_ => true)
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials());
});

builder.Services.AddSingleton<IConnectionMultiplexer>(sp =>
{
    var opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<OrchestratorOptions>>().Value;
    return ConnectionMultiplexer.Connect(opts.BuildRedisConnectionString());
});

builder.Services.AddSingleton<DatabaseInitializer>();
builder.Services.AddSingleton<OrchestratorRepository>();
builder.Services.AddSingleton<RedisWorkerStateService>();
builder.Services.AddSingleton<RabbitMqOrchestratorService>();

builder.Services.AddHostedService<OcrResultConsumerService>();
builder.Services.AddHostedService<ControlEventsConsumerService>();
builder.Services.AddHostedService<TelemetryBroadcasterService>();

var app = builder.Build();

// Initialize PostgreSQL schema on startup (retries briefly if DB is still warming up)
using (var scope = app.Services.CreateScope())
{
    var dbInit = scope.ServiceProvider.GetRequiredService<DatabaseInitializer>();
    var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
    for (int attempt = 1; attempt <= 5; attempt++)
    {
        try
        {
            await dbInit.InitializeAsync();
            break;
        }
        catch (Exception ex) when (attempt < 5)
        {
            logger.LogWarning(ex, "PostgreSQL init attempt {Attempt}/5 failed; retrying in 3s...", attempt);
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
    }
}

app.UseCors();
app.UseSwagger();
app.UseSwaggerUI();

app.MapControllers();
app.MapHub<DigitizationOpsHub>("/hubs/digitization-ops");
app.MapGet("/health", () => Results.Ok(new
{
    service = "mod03-orchestrator",
    status = "HEALTHY",
    timestamp = DateTimeOffset.UtcNow
}));

app.Run();

