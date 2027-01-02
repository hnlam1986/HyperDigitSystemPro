using System.Text.Json;
using Microsoft.Extensions.Options;
using Mod03.Orchestrator.Configuration;
using Mod03.Orchestrator.Contracts;
using StackExchange.Redis;

namespace Mod03.Orchestrator.Services;

/// <summary>
/// Manages MOD-02 Redis namespace keys:
///   - mod02:worker:{node_id}:heartbeat (TTL 30s, written by MOD-02)
///   - mod02:worker:{node_id}:config    (written by MOD-03 / MOD-02)
///   - mod02:job:{job_id}:cancel        (written by MOD-03 for safe page-level cancellation)
/// </summary>
public sealed class RedisWorkerStateService(
    IConnectionMultiplexer redis,
    IOptions<OrchestratorOptions> options,
    ILogger<RedisWorkerStateService> logger)
{
    private readonly OrchestratorOptions _options = options.Value;

    public static string HeartbeatKey(string nodeId) => $"mod02:worker:{nodeId}:heartbeat";
    public static string ConfigKey(string nodeId) => $"mod02:worker:{nodeId}:config";
    public static string CancelKey(string jobId) => $"mod02:job:{jobId}:cancel";

    public async Task<WorkerHeartbeatDto?> GetWorkerHeartbeatAsync(string nodeId)
    {
        var db = redis.GetDatabase(_options.RedisDb);
        var raw = await db.StringGetAsync(HeartbeatKey(nodeId));
        if (!raw.HasValue)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<WorkerHeartbeatDto>(raw.ToString(), Mod03JsonDefaults.Options);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Malformed heartbeat JSON in Redis for node {NodeId}", nodeId);
            return null;
        }
    }

    public async Task<IReadOnlyList<WorkerHeartbeatDto>> ListActiveWorkersAsync()
    {
        var result = new List<WorkerHeartbeatDto>();
        var db = redis.GetDatabase(_options.RedisDb);
        var endpoints = redis.GetEndPoints();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var ep in endpoints)
        {
            var server = redis.GetServer(ep);
            if (!server.IsConnected)
            {
                continue;
            }

            await foreach (var key in server.KeysAsync(database: _options.RedisDb, pattern: "mod02:worker:*:heartbeat"))
            {
                var keyStr = key.ToString();
                if (!seen.Add(keyStr))
                {
                    continue;
                }

                var raw = await db.StringGetAsync(key);
                if (!raw.HasValue)
                {
                    continue;
                }

                try
                {
                    var hb = JsonSerializer.Deserialize<WorkerHeartbeatDto>(raw.ToString(), Mod03JsonDefaults.Options);
                    if (hb is not null)
                    {
                        result.Add(hb);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed deserializing heartbeat key {Key}", keyStr);
                }
            }
        }

        return result.OrderBy(w => w.NodeId, StringComparer.Ordinal).ToList();
    }

    public async Task SetWorkerConfigAsync(string nodeId, WorkerConfigDto config)
    {
        var db = redis.GetDatabase(_options.RedisDb);
        var json = JsonSerializer.Serialize(config, Mod03JsonDefaults.Options);
        await db.StringSetAsync(ConfigKey(nodeId), json);
    }

    public async Task SetJobCancelFlagAsync(string jobId, string reason, string actorId)
    {
        var db = redis.GetDatabase(_options.RedisDb);
        var payload = JsonSerializer.Serialize(new
        {
            cancelled = true,
            reason,
            actor_id = actorId,
            requested_at = DateTimeOffset.UtcNow
        });
        await db.StringSetAsync(
            CancelKey(jobId),
            payload,
            TimeSpan.FromSeconds(_options.CancelFlagTtlSeconds));
    }

    public async Task ClearHoSoLockAsync(string hosoCode)
    {
        if (string.IsNullOrWhiteSpace(hosoCode)) return;
        try
        {
            var db = redis.GetDatabase(_options.RedisDb);
            await db.KeyDeleteAsync($"mod04:hoso:lock:{hosoCode}");
            await db.KeyDeleteAsync($"lock:hoso:{hosoCode}");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Non-fatal: failed clearing Redis lock for hoso {HosoCode}", hosoCode);
        }
    }
}

