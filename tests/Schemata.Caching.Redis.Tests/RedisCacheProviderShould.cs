using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Caching.Skeleton;
using StackExchange.Redis;
using Xunit;

namespace Schemata.Caching.Redis.Tests;

[Trait("Layer", "Unit")]
public class RedisCacheProviderShould
{
    [Theory]
    [InlineData("plain", "{plain}")]
    [InlineData("", "{E3B0C44298FC1C149AFBF4C8996FB924}:")]
    [InlineData("E3B0C44298FC1C149AFBF4C8996FB924", "{E3B0C44298FC1C149AFBF4C8996FB924}")]
    [InlineData("a{}b", null)]
    [InlineData("{tenant}:雪", null)]
    [InlineData("a}b", null)]
    [InlineData("a{b", null)]
    public async Task Frame_Script_And_Deletion_Keys_In_The_Same_Cluster_Slot(string key, string? suffix) {
        var db = new Mock<IDatabase>(MockBehavior.Strict);
        RedisKey[]? written = null;
        db.Setup(d => d.ScriptEvaluateAsync(It.IsAny<byte[]>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), CommandFlags.None))
          .Callback((byte[] _, RedisKey[] keys, RedisValue[] _, CommandFlags _) => written = keys)
          .ReturnsAsync(RedisResult.Create(1));
        db.Setup(d => d.KeyDeleteAsync(It.Is<RedisKey[]>(keys => keys.SequenceEqual(written!)), CommandFlags.None))
          .ReturnsAsync(2);
        var cache = CreateProvider(db);

        await cache.SetAsync(key, [1], new());
        await cache.RemoveAsync(key);
        await cache.CollectionClearAsync(key);

        var keys = Assert.IsType<RedisKey[]>(written);
        Assert.Equal(2, keys.Length);
        var data = keys[0].ToString();
        var meta = keys[1].ToString();
        var frame = suffix ?? $"{{{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16))}}}:{key}";
        Assert.Equal(RedisConstants.DataPrefix + frame, data);
        Assert.Equal(RedisConstants.MetaPrefix + frame, meta);
        Assert.Equal(Slot(data), Slot(meta));
        db.Verify(d => d.KeyDeleteAsync(It.Is<RedisKey[]>(deleted => deleted.SequenceEqual(keys)), CommandFlags.None), Times.Exactly(2));
    }

    [Fact]
    public async Task RemoveAsync_PendingDeleteFailure_PropagatesToCaller() {
        var pending = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var db = new Mock<IDatabase>(MockBehavior.Strict);
        db.Setup(d => d.KeyDeleteAsync(It.IsAny<RedisKey[]>(), CommandFlags.None)).Returns(pending.Task);
        var failure = new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "Redis unavailable");

        var deletion = CreateProvider(db).RemoveAsync("entry");
        Assert.False(deletion.IsCompleted);
        pending.SetException(failure);

        var observed = await Assert.ThrowsAsync<RedisConnectionException>(() => deletion.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Same(failure, observed);
    }

    [Theory]
    [InlineData("get", true)]
    [InlineData("get", false)]
    [InlineData("members", true)]
    [InlineData("members", false)]
    [InlineData("refresh", false)]
    [InlineData("remove", false)]
    [InlineData("remove-empty", false)]
    [InlineData("remove-bulk", false)]
    public async Task Access_Uses_One_Hash_Evaluation(string operation, bool hit) {
        var db = new Mock<IDatabase>(MockBehavior.Strict);
        var clock = new FakeClock();
        var members = Enumerable.Range(0, 1200).Select(i => "m" + i).ToArray();
        var values = new List<RedisValue> { clock.GetUtcNow().ToUnixTimeMilliseconds(), 0 };
        switch (operation) {
            case "remove": values.Add("single"); break;
            case "remove-bulk": values.AddRange(members.Select(m => (RedisValue)m)); break;
        }
        var reply = operation switch {
            "get" => RedisResult.Create(hit ? (RedisValue)new byte[] { 0, 255 } : RedisValue.Null),
            "members" => RedisResult.Create(hit ? [(RedisValue)"member"] : Array.Empty<RedisValue>()),
            _ => RedisResult.Create(1),
        };
        db.Setup(d => d.ScriptEvaluateAsync(It.Is<byte[]>(hash => hash.Length == 20), It.IsAny<RedisKey[]>(),
                       It.Is<RedisValue[]>(arguments => arguments.SequenceEqual(values)), CommandFlags.None))
          .ReturnsAsync(reply);
        var cache = CreateProvider(db, clock);

        switch (operation) {
            case "get": Assert.Equal(hit ? new byte[] { 0, 255 } : null, await cache.GetAsync("entry")); break;
            case "members": Assert.Equal(hit ? new[] { "member" } : null, await cache.CollectionMembersAsync("entry")); break;
            case "refresh": await cache.RefreshAsync("entry"); break;
            case "remove": await cache.CollectionRemoveAsync("entry", "single"); break;
            case "remove-empty": await cache.CollectionRemoveAsync("entry", Array.Empty<string>()); break;
            case "remove-bulk": await cache.CollectionRemoveAsync("entry", members); break;
        }

        Assert.Single(db.Invocations);
    }

    [Fact]
    public async Task Concurrent_Cold_Reads_Fall_Back_To_The_Matching_Script_And_Warm_Read_Uses_Only_Hash() {
        var db = new Mock<IDatabase>(MockBehavior.Strict);
        var response = RedisResult.Create((RedisValue)"value");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<RedisResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[]? digest = null;
        var fallbacks = 0;
        db.Setup(d => d.ScriptEvaluateAsync(It.IsAny<byte[]>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), CommandFlags.None))
          .Returns((byte[] hash, RedisKey[] _, RedisValue[] _, CommandFlags _) => {
              digest = hash;
              return release.Task.IsCompleted
                  ? Task.FromResult(response)
                  : Task.FromException<RedisResult>(new RedisServerException(RedisErrorKind.NoScript, CommandFlags.None,
                      "NOSCRIPT No matching script. Please use EVAL."));
          });
        db.Setup(d => d.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), CommandFlags.NoScriptCache))
          .Returns((string script, RedisKey[] _, RedisValue[] _, CommandFlags _) => {
              Assert.Equal(SHA1.HashData(Encoding.UTF8.GetBytes(script)), digest);
              if (Interlocked.Increment(ref fallbacks) == 2) entered.SetResult();
              return release.Task;
          });
        var cache = CreateProvider(db);

        var first = cache.GetAsync("entry");
        var second = cache.GetAsync("entry");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        release.SetResult(response);
        foreach (var result in await Task.WhenAll(first, second)) Assert.Equal("value"u8.ToArray(), result);

        Assert.Equal("value"u8.ToArray(), await cache.GetAsync("entry"));
        Assert.Equal(2, fallbacks);
        Assert.Equal(5, db.Invocations.Count);
    }

    [Theory]
    [InlineData("get")]
    [InlineData("refresh")]
    [InlineData("members")]
    [InlineData("remove")]
    [InlineData("remove-bulk")]
    public async Task Missing_Access_Script_Resamples_Time_On_Text_Evaluation(string operation) {
        var db = new Mock<IDatabase>(MockBehavior.Strict);
        var clock = new FakeClock();
        var initial = clock.GetUtcNow();
        var retry = initial.AddMilliseconds(80).AddTicks(13);
        var reply = operation switch {
            "get" => RedisResult.Create((RedisValue)"value"),
            "members" => RedisResult.Create(new RedisValue[] { "member" }),
            _ => RedisResult.Create(1),
        };
        RedisValue[] members = operation switch {
            "remove" => new RedisValue[] { "first" },
            "remove-bulk" => ["first", "second"],
            _ => [],
        };
        RedisValue[] first = [initial.ToUnixTimeMilliseconds(), 0, .. members];
        RedisValue[] second = [retry.ToUnixTimeMilliseconds(), 13, .. members];
        db.Setup(d => d.ScriptEvaluateAsync(It.IsAny<byte[]>(),
                       It.Is<RedisKey[]>(keys => EntryKeys(keys)), It.Is<RedisValue[]>(values => values.SequenceEqual(first)),
                       CommandFlags.None))
          .Returns(() => {
              clock.Now = retry;
              return Task.FromException<RedisResult>(new RedisServerException(RedisErrorKind.NoScript, CommandFlags.None, "NOSCRIPT No matching script"));
          });
        db.Setup(d => d.ScriptEvaluateAsync(It.IsAny<string>(),
                       It.Is<RedisKey[]>(keys => EntryKeys(keys)), It.Is<RedisValue[]>(values => values.SequenceEqual(second)),
                       CommandFlags.NoScriptCache))
          .ReturnsAsync(reply);

        var cache = CreateProvider(db, clock);
        switch (operation) {
            case "get": Assert.Equal("value"u8.ToArray(), await cache.GetAsync("entry")); break;
            case "refresh": await cache.RefreshAsync("entry"); break;
            case "members": Assert.Equal(["member"], await cache.CollectionMembersAsync("entry")); break;
            case "remove": await cache.CollectionRemoveAsync("entry", "first"); break;
            case "remove-bulk": await cache.CollectionRemoveAsync("entry", new[] { "first", "second" }); break;
        }
        Assert.Equal(2, db.Invocations.Count);
    }

    [Theory]
    [InlineData("set", true, 80)]
    [InlineData("set", false, 100)]
    [InlineData("add", true, 80)]
    [InlineData("add", true, 100)]
    [InlineData("replace", false, 80)]
    [InlineData("replace", true, 101)]
    [InlineData("collection-add", true, 80)]
    [InlineData("collection-add", false, 101)]
    public async Task Missing_Write_Script_Reuses_Original_Deadline(string operation, bool relative, int delayMs) {
        var db = new Mock<IDatabase>(MockBehavior.Strict);
        var clock = new FakeClock();
        var initial = clock.GetUtcNow();
        var deadline = initial.AddMilliseconds(100);
        var options = new CacheEntryOptions {
            SlidingExpiration = TimeSpan.FromMilliseconds(50),
            AbsoluteExpiration = relative ? initial.AddSeconds(2) : deadline,
            AbsoluteExpirationRelativeToNow = relative ? TimeSpan.FromMilliseconds(100) : null,
        };
        var metadata = FormattableString.Invariant($"50:{deadline.ToUnixTimeMilliseconds()}:0");
        var first = MutationArguments(operation, 50, metadata);
        db.Setup(d => d.ScriptEvaluateAsync(It.IsAny<byte[]>(),
                       It.Is<RedisKey[]>(keys => EntryKeys(keys)), It.Is<RedisValue[]>(values => values.SequenceEqual(first)),
                       CommandFlags.None))
          .Returns(() => {
              clock.Now = initial.AddMilliseconds(delayMs);
              return Task.FromException<RedisResult>(new RedisServerException(RedisErrorKind.NoScript, CommandFlags.None, "NOSCRIPT No matching script"));
          });
        var expired = delayMs >= 100;
        if (!expired) {
            var second = MutationArguments(operation, 100 - delayMs, metadata);
            db.Setup(d => d.ScriptEvaluateAsync(It.IsAny<string>(),
                           It.Is<RedisKey[]>(keys => EntryKeys(keys)), It.Is<RedisValue[]>(values => values.SequenceEqual(second)),
                           CommandFlags.NoScriptCache))
              .ReturnsAsync(RedisResult.Create(1));
        } else if (operation == "set") {
            db.Setup(d => d.KeyDeleteAsync(It.Is<RedisKey[]>(keys => EntryKeys(keys)), CommandFlags.None)).ReturnsAsync(2);
        }

        var cache = CreateProvider(db, clock);
        switch (operation) {
            case "set": await cache.SetAsync("entry", [0, 255], options); break;
            case "add": Assert.Equal(!expired, await cache.TryAddAsync("entry", [0, 255], options)); break;
            case "replace": Assert.Equal(!expired, await cache.TryReplaceAsync("entry", [1, 9], [0, 255], options)); break;
            case "collection-add": await cache.CollectionAddAsync("entry", "member", options); break;
        }
        Assert.Equal(!expired || operation == "set" ? 2 : 1, db.Invocations.Count);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public async Task Compare_And_Write_Passes_Exact_Bytes_To_The_Framed_Pair_And_Reports_Redis_Result(bool replace, int outcome) {
        var db = new Mock<IDatabase>(MockBehavior.Strict);
        var expected = new byte[] { 0, 255, 17 };
        var replacement = new byte[] { 9, 0, 254 };
        RedisValue[] arguments = replace ? [expected, replacement, -1, RedisValue.EmptyString] : [expected];
        const string logical = "own}{key";
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(logical)).AsSpan(0, 16));
        RedisKey[] pair = [$"__data__:{{{digest}}}:{logical}", $"__meta__:{{{digest}}}:{logical}"];
        db.Setup(d => d.ScriptEvaluateAsync(It.IsAny<byte[]>(),
                       It.Is<RedisKey[]>(keys => keys.SequenceEqual(pair)), It.Is<RedisValue[]>(values => values.SequenceEqual(arguments)),
                       CommandFlags.None))
          .ReturnsAsync(RedisResult.Create(outcome));

        var cache = CreateProvider(db);
        var result = replace
            ? await cache.TryReplaceAsync(logical, expected, replacement, new())
            : await cache.TryRemoveAsync(logical, expected);

        Assert.Equal(outcome == 1, result);
        Assert.Single(db.Invocations);
    }

    [Theory]
    [InlineData("ERR script includes NOSCRIPT in its error details", RedisErrorKind.UnknownError)]
    [InlineData("NOSCRIPTED not the Redis error code", RedisErrorKind.Unknown)]
    [InlineData("WRONGTYPE Operation against a key holding the wrong kind of value", RedisErrorKind.WrongType)]
    public async Task Script_Errors_Other_Than_Noscript_Are_Not_Retried(string message, RedisErrorKind kind) {
        var db = new Mock<IDatabase>(MockBehavior.Strict);
        var failure = new RedisServerException(kind, CommandFlags.None, message);
        db.Setup(d => d.ScriptEvaluateAsync(It.IsAny<byte[]>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), CommandFlags.None))
          .ThrowsAsync(failure);

        Assert.Same(failure, await Assert.ThrowsAsync<RedisServerException>(() => CreateProvider(db).GetAsync("entry")));
        Assert.Single(db.Invocations);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, -1)]
    [InlineData(false, 0)]
    [InlineData(false, -1)]
    public async Task Invalid_Durations_Are_Rejected_Before_Any_Redis_Command(bool sliding, long ticks) {
        var db = new Mock<IDatabase>(MockBehavior.Strict);
        var clock = new FakeClock();
        var cache = CreateProvider(db, clock);
        var duration = TimeSpan.FromTicks(ticks);
        var options = new CacheEntryOptions {
            AbsoluteExpiration = clock.GetUtcNow(),
            SlidingExpiration = sliding ? duration : null,
            AbsoluteExpirationRelativeToNow = sliding ? null : duration,
        };
        var parameter = sliding ? nameof(options.SlidingExpiration) : nameof(options.AbsoluteExpirationRelativeToNow);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(parameter, () => cache.SetAsync("entry", [1], options));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(parameter, () => cache.TryAddAsync("entry", [1], options));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(parameter, () => cache.TryReplaceAsync("entry", [1], [2], options));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(parameter, () => cache.CollectionAddAsync("set", "new", options));
        Assert.Empty(db.Invocations);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Expired_Absolute_Deadline_Deletes_On_Set_And_Does_Not_Write_On_Other_Operations(long ticks) {
        var db = new Mock<IDatabase>(MockBehavior.Strict);
        db.Setup(d => d.KeyDeleteAsync(It.Is<RedisKey[]>(keys => keys.SequenceEqual(new RedisKey[] { "__data__:{entry}", "__meta__:{entry}" })), CommandFlags.None))
          .ReturnsAsync(2);
        var clock = new FakeClock();
        var cache = CreateProvider(db, clock);
        var options = new CacheEntryOptions { AbsoluteExpiration = clock.GetUtcNow().AddTicks(ticks) };

        Assert.False(await cache.TryAddAsync("entry", [1], options));
        Assert.False(await cache.TryReplaceAsync("entry", [1], [2], options));
        await cache.CollectionAddAsync("set", "new", options);
        await cache.SetAsync("entry", [1], options);
        Assert.Single(db.Invocations);
    }

    [Theory]
    [InlineData("set", 2)]
    [InlineData("add", 1)]
    [InlineData("replace", 2)]
    [InlineData("collection-add", 2)]
    public async Task Positive_Submillisecond_Deadline_Is_Encoded_As_One_Millisecond(string operation, int ttlIndex) {
        var db = new Mock<IDatabase>(MockBehavior.Strict);
        var clock = new FakeClock();
        var cache = CreateProvider(db, clock);
        var options = new CacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromTicks(1) };
        db.Setup(d => d.ScriptEvaluateAsync(It.IsAny<byte[]>(), It.IsAny<RedisKey[]>(),
                       It.Is<RedisValue[]>(values => values[ttlIndex] == 1), CommandFlags.None))
          .ReturnsAsync(RedisResult.Create(1));

        switch (operation) {
            case "set": await cache.SetAsync("entry", [1], options); break;
            case "add": Assert.True(await cache.TryAddAsync("entry", [1], options)); break;
            case "replace": Assert.True(await cache.TryReplaceAsync("entry", [1], [2], options)); break;
            case "collection-add": await cache.CollectionAddAsync("set", "member", options); break;
        }
        Assert.Single(db.Invocations);
    }

    [Fact]
    public async Task AddRedisCache_Routes_Outlet_Operations_To_Redis_Until_A_Later_Selection() {
        var db = new Mock<IDatabase>(MockBehavior.Strict);
        db.Setup(d => d.ScriptEvaluateAsync(It.IsAny<byte[]>(), It.Is<RedisKey[]>(keys => keys[0] == "__data__:{entry}"),
                       It.IsAny<RedisValue[]>(), CommandFlags.None))
          .ReturnsAsync(RedisResult.Create(1));
        var services = new ServiceCollection();
        services.AddSingleton(Multiplexer(db));
        services.AddRedisCache();

        using (var provider = services.BuildServiceProvider()) {
            await provider.GetRequiredService<ICacheProvider>().SetAsync("entry", [1], new());
        }

        var writes = new List<string>();
        var replacement = new Mock<ICacheBackend>();
        replacement.Setup(cache => cache.SetAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
                        It.IsAny<CancellationToken>()))
                   .Callback((string key, byte[] _, CacheEntryOptions _, CancellationToken _) => writes.Add(key))
                   .Returns(Task.CompletedTask);
        services.AddCacheBackend(_ => replacement.Object);

        using (var provider = services.BuildServiceProvider()) {
            await provider.GetRequiredService<ICacheProvider>().SetAsync("other", [2], new());
        }
        Assert.Equal("other", Assert.Single(writes));
        Assert.Single(db.Invocations);
    }

    [Fact]
    public void AddRedisCache_Exposes_No_Synchronous_Capability() {
        var services = new ServiceCollection();
        services.AddSingleton(new Mock<IConnectionMultiplexer>(MockBehavior.Strict).Object);
        services.AddRedisCache();
        using var provider = services.BuildServiceProvider();

        Assert.Null(provider.GetService<ISynchronousCacheBackend>());
    }

    private static bool EntryKeys(RedisKey[] keys) =>
        keys.Length == 2 && keys[0] == "__data__:{entry}" && keys[1] == "__meta__:{entry}";

    private static RedisValue[] MutationArguments(string operation, int ttl, string metadata) => operation switch {
        "set" => ["SET", new byte[] { 0, 255 }, ttl, metadata],
        "add" => [new byte[] { 0, 255 }, ttl, metadata],
        "replace" => [new byte[] { 1, 9 }, new byte[] { 0, 255 }, ttl, metadata],
        "collection-add" => ["SADD", "member", ttl, metadata],
        _ => throw new ArgumentOutOfRangeException(nameof(operation)),
    };

    private static int Slot(string key) {
        var start = key.IndexOf('{') + 1;
        var end = key.IndexOf('}', start);
        var hashKey = end > start ? key[start..end] : key;
        ushort crc = 0;
        foreach (var b in Encoding.UTF8.GetBytes(hashKey)) {
            crc ^= (ushort)(b << 8);
            for (var i = 0; i < 8; i++) crc = (ushort)((crc << 1) ^ ((crc & 0x8000) != 0 ? 0x1021 : 0));
        }
        return crc % 16384;
    }

    private static RedisCacheBackend CreateProvider(Mock<IDatabase> database, TimeProvider? clock = null) => new(Multiplexer(database), clock);

    private static IConnectionMultiplexer Multiplexer(Mock<IDatabase> database) {
        var multiplexer = new Mock<IConnectionMultiplexer>(MockBehavior.Strict);
        multiplexer.Setup(connection => connection.GetDatabase(-1, null)).Returns(database.Object);
        return multiplexer.Object;
    }

    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
