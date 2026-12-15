using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Caching.Skeleton;
using StackExchange.Redis;

namespace Schemata.Caching.Redis;

/// <summary>Asynchronous Redis cache with same-slot data and sliding expiration metadata.</summary>
public sealed class RedisCacheBackend : ICacheBackend
{
    private const string ExpireAfterWrite = """
        local function expire(ttl, metadata)
            if ttl > 0 then
                redis.call('PEXPIRE', KEYS[1], ttl)
            end
            if metadata ~= '' then
                redis.call('SET', KEYS[2], metadata, 'PX', ttl)
            else
                redis.call('DEL', KEYS[2])
            end
        end
        """;

    private const string RefreshSliding = """
        local function refresh()
            local metadata = redis.call('GET', KEYS[2])
            if not metadata then return end
            local sliding, absolute, ticks = string.match(metadata, '^(%d+):(-?%d+):(%d+)$')
            local ttl = tonumber(sliding or metadata)
            if absolute then
                local remaining = tonumber(absolute) - tonumber(ARGV[1])
                    + math.ceil((tonumber(ticks) - tonumber(ARGV[2])) / 10000)
                ttl = math.min(ttl, remaining)
            end
            if ttl > 0 then
                redis.call('PEXPIRE', KEYS[1], ttl)
                redis.call('PEXPIRE', KEYS[2], ttl)
            end
        end
        """;

    private static readonly Script Write = new(ExpireAfterWrite + "\n" + """
        redis.call(ARGV[1], KEYS[1], ARGV[2])
        local ttl = tonumber(ARGV[3])
        if ttl < 0 and ARGV[1] == 'SADD' then redis.call('PERSIST', KEYS[1]) end
        expire(ttl, ARGV[4])
        return 1
        """);

    private static readonly Script Add = new(ExpireAfterWrite + "\n" + """
        if redis.call('EXISTS', KEYS[1]) ~= 0 then return 0 end
        redis.call('SET', KEYS[1], ARGV[1])
        expire(tonumber(ARGV[2]), ARGV[3])
        return 1
        """);

    private static readonly Script Replace = new(ExpireAfterWrite + "\n" + """
        if redis.call('GET', KEYS[1]) ~= ARGV[1] then return 0 end
        redis.call('SET', KEYS[1], ARGV[2])
        expire(tonumber(ARGV[3]), ARGV[4])
        return 1
        """);

    private static readonly Script RemoveValue = new("""
        if redis.call('GET', KEYS[1]) ~= ARGV[1] then return 0 end
        redis.call('DEL', KEYS[1], KEYS[2])
        return 1
        """);

    private static readonly Script GetAndRefresh = new(RefreshSliding + "\n" + """
        local value = redis.call('GET', KEYS[1])
        if value then refresh() end
        return value
        """, usesAccessTime: true);

    private static readonly Script RefreshEntry = new(RefreshSliding + "\n" + """
        if redis.call('EXISTS', KEYS[1]) ~= 0 then refresh() end
        return 1
        """, usesAccessTime: true);

    private static readonly Script MembersAndRefresh = new(RefreshSliding + "\n" + """
        local members = redis.call('SMEMBERS', KEYS[1])
        if #members > 0 then refresh() end
        return members
        """, usesAccessTime: true);

    private static readonly Script RemoveMembers = new(RefreshSliding + "\n" + """
        for first = 3, #ARGV, 512 do
            redis.call('SREM', KEYS[1], unpack(ARGV, first, math.min(first + 511, #ARGV)))
        end
        if redis.call('EXISTS', KEYS[1]) == 0 then
            redis.call('DEL', KEYS[2])
        else
            refresh()
        end
        return 1
        """, usesAccessTime: true);

    private readonly IDatabase    _db;
    private readonly TimeProvider _time;

    /// <summary>Initializes a new instance using the default database from the supplied multiplexer.</summary>
    public RedisCacheBackend(IConnectionMultiplexer multiplexer, TimeProvider? time = null) {
        _db   = multiplexer.GetDatabase();
        _time = time ?? TimeProvider.System;
    }

    public async Task<byte[]?> GetAsync(string key, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        var result = await EvaluateAsync(GetAndRefresh, Frame(key), new RedisValue[2]);
        return (byte[]?)result;
    }

    public Task RefreshAsync(string key, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        return EvaluateAsync(RefreshEntry, Frame(key), new RedisValue[2]);
    }

    public async Task SetAsync(string key, byte[] value, CacheEntryOptions options, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        if (await TryWriteAsync(Write, key, options, value, prefix: "SET") is null) {
            await _db.KeyDeleteAsync(Frame(key));
        }
    }

    public async Task<bool> TryAddAsync(string key, byte[] value, CacheEntryOptions options, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        var result = await TryWriteAsync(Add, key, options, value);
        return (long?)result == 1;
    }

    public async Task<bool> TryReplaceAsync(
        string            key,
        byte[]            expected,
        byte[]            replacement,
        CacheEntryOptions options,
        CancellationToken ct = default
    ) {
        ct.ThrowIfCancellationRequested();
        var result = await TryWriteAsync(Replace, key, options, replacement, prefix: expected);
        return (long?)result == 1;
    }

    public async Task<bool> TryRemoveAsync(string key, byte[] expected, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        var result = await EvaluateAsync(RemoveValue, Frame(key), [expected]);
        return (long?)result == 1;
    }

    public Task RemoveAsync(string key, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        return _db.KeyDeleteAsync(Frame(key));
    }

    public Task CollectionAddAsync(string key, string member, CacheEntryOptions options, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        return TryWriteAsync(Write, key, options, member, prefix: "SADD");
    }

    public async Task<IReadOnlyList<string>?> CollectionMembersAsync(string key, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        var result = await EvaluateAsync(MembersAndRefresh, Frame(key), new RedisValue[2]);
        return (string[]?)result is { Length: > 0 } members ? members : null;
    }

    public Task CollectionRemoveAsync(string key, ICollection<string> members, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        var values = new RedisValue[members.Count + 2];
        var index = 2;
        foreach (var member in members) values[index++] = member;
        return EvaluateAsync(RemoveMembers, Frame(key), values);
    }

    public Task CollectionRemoveAsync(string key, string member, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        return EvaluateAsync(RemoveMembers, Frame(key), [default, default, member]);
    }

    public Task CollectionClearAsync(string key, CancellationToken ct = default) => RemoveAsync(key, ct);

    private async Task<RedisResult?> EvaluateAsync(
        Script          script,
        RedisKey[]      keys,
        RedisValue[]    values,
        WriteExpiration expiration = default
    ) {
        if (script.UsesAccessTime) SetAccessTime(values);
        try {
            return await _db.ScriptEvaluateAsync(script.Hash, keys, values);
        } catch (RedisServerException ex) when (ex.Message == "NOSCRIPT" || ex.Message.StartsWith("NOSCRIPT ", StringComparison.Ordinal)) {
            if (script.UsesAccessTime) {
                SetAccessTime(values);
            } else if (expiration.Deadline is not null) {
                var ttl = expiration.GetTtl(_time.GetUtcNow());
                if (ttl == 0) return null;

                values[^2] = ttl;
            }

            return await _db.ScriptEvaluateAsync(script.Text, keys, values, CommandFlags.NoScriptCache);
        }
    }

    private Task<RedisResult?> TryWriteAsync(
        Script            script,
        string            key,
        CacheEntryOptions options,
        RedisValue        value,
        RedisValue?       prefix = null
    ) {
        options.Validate();
        var now = _time.GetUtcNow();
        var expiration = new WriteExpiration(
            options.GetAbsoluteExpiration(now),
            options.SlidingExpiration is { } sliding ? CeilingMilliseconds(sliding) : -1);
        var ttl = expiration.GetTtl(now);
        if (ttl == 0) return Task.FromResult<RedisResult?>(null);

        var metadata = expiration.Metadata;
        RedisValue[] values = prefix is { } first ? [first, value, ttl, metadata] : [value, ttl, metadata];
        return EvaluateAsync(script, Frame(key), values, expiration);
    }

    private void SetAccessTime(RedisValue[] values) {
        var now = _time.GetUtcNow();
        values[0] = now.ToUnixTimeMilliseconds();
        values[1] = SubMillisecondTicks(now);
    }

    private static long CeilingMilliseconds(TimeSpan duration) => 1 + (duration.Ticks - 1) / TimeSpan.TicksPerMillisecond;

    private static long SubMillisecondTicks(DateTimeOffset time) => time.UtcTicks % TimeSpan.TicksPerMillisecond;

    private static RedisKey[] Frame(string key) {
        ArgumentNullException.ThrowIfNull(key);
        var suffix = key.Length != 0 && key.AsSpan().IndexOfAny('{', '}') < 0
            ? $"{{{key}}}"
            : $"{{{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16))}}}:{key}";
        return [RedisConstants.DataPrefix + suffix, RedisConstants.MetaPrefix + suffix];
    }

    private readonly record struct WriteExpiration(DateTimeOffset? Deadline, long SlidingMs)
    {
        // Keep millisecond and tick components separate: Lua numbers cannot hold UTC ticks exactly.
        public RedisValue Metadata => SlidingMs < 0
            ? RedisValue.EmptyString
            : Deadline is { } at
                ? FormattableString.Invariant($"{SlidingMs}:{at.ToUnixTimeMilliseconds()}:{SubMillisecondTicks(at)}")
                : SlidingMs;

        public long GetTtl(DateTimeOffset now) {
            if (Deadline is not { } at) return SlidingMs;

            var remaining = at - now;
            if (remaining <= TimeSpan.Zero) return 0;

            var absoluteMs = CeilingMilliseconds(remaining);
            return SlidingMs < 0 ? absoluteMs : Math.Min(SlidingMs, absoluteMs);
        }
    }

    private sealed class Script(string text, bool usesAccessTime = false)
    {
        public string Text { get; } = text;

        public byte[] Hash { get; } = SHA1.HashData(Encoding.UTF8.GetBytes(text));

        public bool UsesAccessTime { get; } = usesAccessTime;
    }
}
