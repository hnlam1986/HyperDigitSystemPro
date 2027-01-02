using Mod04.IndexingApi.Configuration;
using Mod04.IndexingApi.Data;
using Mod04.IndexingApi.Hubs;
using Mod04.IndexingApi.Services;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<IndexingApiOptions>(
    builder.Configuration.GetSection(IndexingApiOptions.SectionName));

builder.Services.AddSingleton<IConnectionMultiplexer>(sp =>
{
    var opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<IndexingApiOptions>>().Value;
    return ConnectionMultiplexer.Connect(opts.RedisConnectionString);
});

builder.Services.AddSingleton<DatabaseInitializer>();
builder.Services.AddSingleton<IndexingRepository>();
builder.Services.AddSingleton<BatchManagementRepository>();
builder.Services.AddSingleton<AuthService>();
builder.Services.AddSingleton<AuthRepository>();
builder.Services.AddSingleton<RedisHoSoLockService>();
builder.Services.AddSingleton<RustFsStorageService>();
builder.Services.AddSingleton<DocumentSplitService>();
builder.Services.AddSingleton<PadesSignatureService>();
builder.Services.AddHttpClient();

builder.Services.AddControllers();
builder.Services.AddSignalR();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new()
    {
        Title = "HyperDigitSystemPro — MOD-04 Metadata & Indexing API (TT05/2025/TT-BNV)",
        Version = "v1"
    });
});

builder.Services.AddCors(opt =>
{
    opt.AddDefaultPolicy(policy =>
        policy.SetIsOriginAllowed(_ => true)
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials());
});

var app = builder.Build();

// Idempotently initialize TT05 3-level tables & lookup catalogs with startup retry
using (var scope = app.Services.CreateScope())
{
    var initializer = scope.ServiceProvider.GetRequiredService<DatabaseInitializer>();
    var authRepo = scope.ServiceProvider.GetRequiredService<AuthRepository>();
    var startupLogger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
    for (int attempt = 1; attempt <= 5; attempt++)
    {
        try
        {
            await initializer.InitializeAsync();
            await authRepo.EnsureDefaultAdminSeededAsync();
            break;
        }
        catch (Exception ex) when (attempt < 5)
        {
            startupLogger.LogWarning(ex, "PostgreSQL init attempt {Attempt}/5 failed; retrying in 3s...", attempt);
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
    }
}

app.UseCors();

// Lightweight HS256 JWT authentication middleware (attaches AuthUser to HttpContext.Items)
app.Use(async (context, next) =>
{
    var authHeader = context.Request.Headers.Authorization.FirstOrDefault();
    if (!string.IsNullOrWhiteSpace(authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
    {
        var token = authHeader["Bearer ".Length..].Trim();
        var authService = context.RequestServices.GetRequiredService<AuthService>();
        var user = authService.ValidateJwt(token);
        if (user is not null)
        {
            context.Items["AuthUser"] = user;
        }
    }
    await next();
});

app.UseSwagger();
app.UseSwaggerUI();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok", service = "mod04-indexing-api" }));
app.MapHub<QcEventsHub>("/hubs/qc-events");
app.MapControllers();

app.Run();

