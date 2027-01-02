using System.Text.Json;
using Microsoft.Extensions.Options;
using Mod04.IndexingApi.Configuration;
using Mod04.IndexingApi.Contracts;
using StackExchange.Redis;

namespace Mod04.IndexingApi.Services;

/// <summary>
/// Pessimistic lock for Hồ sơ editing in Redis (SRS 5.4: TTL 10 minutes, heartbeat every 60s).
/// Key: mod04:lock:hoso:{hosoCode}
/// </summary>
public sealed class RedisHoSoLockService(
    IConnectionMultiplexer redis,
    IOptions<IndexingApiOptions> options)
{
    private readonly IDatabase _db = redis.GetDatabase();
    private readonly TimeSpan _ttl = TimeSpan.FromSeconds(Math.Max(60, options.Value.LockTtlSeconds));

    private static string LockKey(string hosoCode) => $"mod04:lock:hoso:{hosoCode}";

    public async Task<LockInfoDto?> GetLockAsync(string hosoCode)
    {
        var raw = await _db.StringGetAsync(LockKey(hosoCode));
        if (raw.IsNullOrEmpty) return null;
        try
        {
            return JsonSerializer.Deserialize<LockInfoDto>(raw.ToString(), Mod04JsonDefaults.Options);
        }
        catch
        {
            return null;
        }
    }

    public async Task<(bool Acquired, LockInfoDto LockInfo)> TryAcquireOrRenewAsync(string hosoCode, string userId)
    {
        var existing = await GetLockAsync(hosoCode);
        if (existing is not null && !string.Equals(existing.LockedBy, userId, StringComparison.OrdinalIgnoreCase))
        {
            return (false, existing);
        }

        var now = DateTimeOffset.UtcNow;
        var info = new LockInfoDto
        {
            HosoCode = hosoCode,
            LockedBy = userId,
            AcquiredAt = existing?.AcquiredAt ?? now,
            ExpiresAt = now.Add(_ttl)
        };
        var json = JsonSerializer.Serialize(info, Mod04JsonDefaults.Options);
        await _db.StringSetAsync(LockKey(hosoCode), json, _ttl);
        return (true, info);
    }

    public async Task<bool> ReleaseAsync(string hosoCode, string userId)
    {
        var existing = await GetLockAsync(hosoCode);
        if (existing is null) return true;
        if (!string.Equals(existing.LockedBy, userId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return await _db.KeyDeleteAsync(LockKey(hosoCode));
    }
}

