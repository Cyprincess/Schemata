using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Schemata.Caching.Memory;
using Schemata.Caching.Skeleton;
using Xunit;

namespace Schemata.Caching.Memory.Integration.Tests;

[Trait("Layer", "Integration")]
public class MemoryCacheProviderShould
{
    [Fact]
    public async Task TryAddAsync_AbsentKey_InsertsAndReturnsTrue() {
        using var provider = CreateProvider();

        var added = await provider.TryAddAsync("k", Bytes("v"), NewOptions());

        Assert.True(added);
        Assert.Equal(Bytes("v"), await provider.GetAsync("k"));
    }

    [Fact]
    public async Task TryAddAsync_PresentKey_ReturnsFalseAndKeepsExisting() {
        using var provider = CreateProvider();
        await provider.SetAsync("k", Bytes("first"), NewOptions());

        var added = await provider.TryAddAsync("k", Bytes("second"), NewOptions());

        Assert.False(added);
        Assert.Equal(Bytes("first"), await provider.GetAsync("k"));
    }

    [Fact]
    public async Task TryReplaceAsync_CurrentEqualsExpected_ReplacesAndReturnsTrue() {
        using var provider = CreateProvider();
        await provider.SetAsync("k", Bytes("a"), NewOptions());

        var swapped = await provider.TryReplaceAsync("k", Bytes("a"), Bytes("b"), NewOptions());

        Assert.True(swapped);
        Assert.Equal(Bytes("b"), await provider.GetAsync("k"));
    }

    [Fact]
    public async Task TryReplaceAsync_CurrentDiffersFromExpected_ReturnsFalseAndKeepsCurrent() {
        using var provider = CreateProvider();
        await provider.SetAsync("k", Bytes("a"), NewOptions());

        var swapped = await provider.TryReplaceAsync("k", Bytes("x"), Bytes("b"), NewOptions());

        Assert.False(swapped);
        Assert.Equal(Bytes("a"), await provider.GetAsync("k"));
    }

    [Fact]
    public async Task TryReplaceAsync_AbsentKey_ReturnsFalse() {
        using var provider = CreateProvider();

        var swapped = await provider.TryReplaceAsync("k", Bytes("a"), Bytes("b"), NewOptions());

        Assert.False(swapped);
        Assert.Null(await provider.GetAsync("k"));
    }

    [Fact]
    public async Task TryRemoveAsync_CurrentEqualsExpected_RemovesAndReturnsTrue() {
        using var provider = CreateProvider();
        await provider.SetAsync("k", Bytes("a"), NewOptions());

        var removed = await provider.TryRemoveAsync("k", Bytes("a"));

        Assert.True(removed);
        Assert.Null(await provider.GetAsync("k"));
    }

    [Fact]
    public async Task TryRemoveAsync_CurrentDiffersFromExpected_ReturnsFalseAndKeepsEntry() {
        using var provider = CreateProvider();
        await provider.SetAsync("k", Bytes("a"), NewOptions());

        var removed = await provider.TryRemoveAsync("k", Bytes("x"));

        Assert.False(removed);
        Assert.Equal(Bytes("a"), await provider.GetAsync("k"));
    }

    [Fact]
    public async Task TryRemoveAsync_AbsentKey_ReturnsFalse() {
        using var provider = CreateProvider();

        var removed = await provider.TryRemoveAsync("k", Bytes("a"));

        Assert.False(removed);
    }

    [Fact]
    public async Task TryAddAsync_ParallelSameKey_ExactlyOneSucceeds() {
        using var provider = CreateProvider();
        const int count = 64;

        var tasks = Enumerable.Range(0, count)
                              .Select(i => Task.Run(() => provider.TryAddAsync("k", Bytes("v" + i), NewOptions())))
                              .ToArray();

        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, results.Count(r => r));
    }

    [Fact]
    public async Task MixedParallelOperations_CompleteWithoutDeadlock() {
        using var provider = CreateProvider();
        const int count = 128;

        // Disjoint keys per task make every compare-and-swap succeed, so a false
        // return or a surviving entry is a defect rather than a scheduling artifact.
        var outcomes = await Task.WhenAll(Enumerable.Range(0, count).Select(i => Task.Run(async () => {
            var key = "key-" + i;

            var added    = await provider.TryAddAsync(key, Bytes("v" + i), NewOptions());
            var replaced = await provider.TryReplaceAsync(key, Bytes("v" + i), Bytes("r"), NewOptions());
            var observed = await provider.GetAsync(key);
            var removed  = await provider.TryRemoveAsync(key, Bytes("r"));

            return (Added: added, Replaced: replaced, Observed: observed, Removed: removed);
        }))).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.All(outcomes, outcome => {
            Assert.True(outcome.Added);
            Assert.True(outcome.Replaced);
            Assert.True(outcome.Removed);
            Assert.Equal(Bytes("r"), outcome.Observed);
        });

        var survivors = await Task.WhenAll(Enumerable.Range(0, count)
                                                  .Select(i => provider.GetAsync("key-" + i)));
        Assert.All(survivors, survivor => Assert.Null(survivor));
    }

    [Fact]
    public async Task Concurrent_Remove_And_Refresh_Cannot_Resurrect_An_Entry() {
        using var provider = CreateProvider();
        await provider.SetAsync("k", Bytes("value"), new() { SlidingExpiration = TimeSpan.FromSeconds(60) });
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const int count = 32;

        var refreshes = Enumerable.Range(0, count).Select(_ => Task.Run(async () => {
            await start.Task;
            await provider.RefreshAsync("k");
        })).ToArray();
        var removes = Enumerable.Range(0, count).Select(_ => Task.Run(async () => {
            await start.Task;
            await provider.RemoveAsync("k");
        })).ToArray();

        start.SetResult();
        await Task.WhenAll(refreshes.Concat(removes)).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Null(await provider.GetAsync("k"));
    }

    [Fact]
    public async Task Sliding_Refresh_Stops_At_Absolute_Deadline() {
        var time = new FakeTimeProvider();
        using var provider = new MemoryCacheBackend(time);
        await provider.SetAsync("k", Bytes("value"), new() {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(10),
            SlidingExpiration = TimeSpan.FromSeconds(4),
        });
        for (var i = 0; i < 3; i++) {
            time.Advance(TimeSpan.FromSeconds(3));
            Assert.Equal(Bytes("value"), await provider.GetAsync("k"));
        }
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(await provider.GetAsync("k"));
        Assert.True(await provider.TryAddAsync("k", Bytes("next"), NewOptions()));
        Assert.False(await provider.TryRemoveAsync("k", Bytes("value")));
        Assert.Equal(Bytes("next"), await provider.GetAsync("k"));
    }

    [Fact]
    public async Task Refresh_Extends_Sliding_Window_Only_Up_To_The_Absolute_Deadline() {
        var time = new FakeTimeProvider();
        using var provider = new MemoryCacheBackend(time);
        await provider.SetAsync("k", Bytes("value"), new() {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(3),
            SlidingExpiration = TimeSpan.FromMinutes(1),
        });

        time.Advance(TimeSpan.FromSeconds(50));
        await provider.RefreshAsync("k");

        time.Advance(TimeSpan.FromSeconds(50));
        Assert.Equal(Bytes("value"), await provider.GetAsync("k"));

        time.Advance(TimeSpan.FromMinutes(3));
        await provider.RefreshAsync("k");
        Assert.Null(await provider.GetAsync("k"));
    }

    [Fact]
    public async Task Refresh_Keeps_A_Pure_Sliding_Entry_Alive_Within_Its_Window() {
        var time = new FakeTimeProvider();
        using var provider = new MemoryCacheBackend(time);
        await provider.SetAsync("k", Bytes("value"), new() { SlidingExpiration = TimeSpan.FromSeconds(4) });

        for (var i = 0; i < 4; i++) {
            time.Advance(TimeSpan.FromSeconds(3));
            await provider.RefreshAsync("k");
        }

        Assert.Equal(Bytes("value"), await provider.GetAsync("k"));
    }

    [Fact]
    public async Task Refresh_Does_Not_Resurrect_An_Entry_Past_Its_Sliding_Window() {
        var time = new FakeTimeProvider();
        using var provider = new MemoryCacheBackend(time);
        await provider.SetAsync("k", Bytes("value"), new() { SlidingExpiration = TimeSpan.FromSeconds(4) });

        time.Advance(TimeSpan.FromSeconds(5));
        await provider.RefreshAsync("k");

        Assert.Null(await provider.GetAsync("k"));
    }

    [Fact]
    public async Task Caller_Mutation_Cannot_Change_Conditional_Write_Identity() {
        using var provider = CreateProvider();
        var input = Bytes("a");
        await provider.SetAsync("k", input, NewOptions());
        input[0] = (byte)'b';
        var output = await provider.GetAsync("k");
        Assert.Equal(Bytes("a"), output);
        output![0] = (byte)'c';
        Assert.True(await provider.TryReplaceAsync("k", Bytes("a"), Bytes("d"), NewOptions()));
        Assert.Equal(Bytes("d"), await provider.GetAsync("k"));
    }

    [Fact]
    public async Task Removing_Old_Members_Preserves_New_Member_And_Expiry() {
        var time = new FakeTimeProvider();
        using var provider = new MemoryCacheBackend(time);
        await provider.CollectionAddAsync("set", "old", NewOptions());
        await provider.CollectionAddAsync("set", "new", new() { AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(2) });
        await provider.CollectionRemoveAsync("set", new[] { "old", "absent" });
        Assert.Equal("new", Assert.Single((await provider.CollectionMembersAsync("set"))!));
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Null(await provider.CollectionMembersAsync("set"));
    }

    [Fact]
    public async Task Concurrent_Collection_Mutations_Through_Both_Remove_Overloads_End_Empty() {
        using var provider = CreateProvider();
        const int count = 32;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var workers = Enumerable.Range(0, count).Select(i => Task.Run(async () => {
            await start.Task;
            await provider.CollectionAddAsync("set", "member-" + i, NewOptions());
            if (i % 2 == 0) {
                await provider.CollectionRemoveAsync("set", new[] { "member-" + i });
            } else {
                await provider.CollectionRemoveAsync("set", "member-" + i);
            }
        })).ToArray();

        start.SetResult();
        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Null(await provider.CollectionMembersAsync("set"));
    }

    [Fact]
    public async Task Synchronous_Members_Round_Trip_And_Share_State_With_Asynchronous_Members() {
        using var provider = new MemoryCacheBackend();
        ISynchronousCacheBackend sync = provider;

        sync.Set("k", Bytes("value"), new CacheEntryOptions { SlidingExpiration = TimeSpan.FromSeconds(4) });

        Assert.Equal(Bytes("value"), sync.Get("k"));
        Assert.Equal(Bytes("value"), await provider.GetAsync("k"));

        sync.Refresh("k");
        sync.Remove("k");

        Assert.Null(sync.Get("k"));
        Assert.Null(await provider.GetAsync("k"));
    }

    [Fact]
    public void Synchronous_Refresh_Keeps_A_Sliding_Entry_Alive_Within_Its_Window() {
        var time = new FakeTimeProvider();
        using var provider = new MemoryCacheBackend(time);
        ISynchronousCacheBackend sync = provider;
        sync.Set("k", Bytes("value"), new CacheEntryOptions { SlidingExpiration = TimeSpan.FromSeconds(4) });

        for (var i = 0; i < 4; i++) {
            time.Advance(TimeSpan.FromSeconds(3));
            sync.Refresh("k");
        }

        Assert.Equal(Bytes("value"), sync.Get("k"));

        time.Advance(TimeSpan.FromSeconds(5));
        sync.Refresh("k");
        Assert.Null(sync.Get("k"));
    }

    [Fact]
    public async Task SizeLimit_Rejects_Writes_That_Exceed_PerEntry_Or_Total_Capacity() {
        const int limit = 32;
        using var provider = new MemoryCacheBackend(sizeLimit: limit);

        var first = Bytes("first---");
        var second = Bytes("second--");
        var third = Bytes("third---");
        await provider.SetAsync("item-0", first, NewOptions());
        await provider.SetAsync("item-1", second, NewOptions());
        await provider.SetAsync("item-2", third, NewOptions());
        Assert.Equal(first, await provider.GetAsync("item-0"));
        Assert.Equal(second, await provider.GetAsync("item-1"));
        Assert.Equal(third, await provider.GetAsync("item-2"));

        for (var i = 3; i < 8; i++) {
            await provider.SetAsync("item-" + i, new byte[8], NewOptions());
        }

        var retainedBytes = 0;
        for (var i = 0; i < 8; i++) {
            retainedBytes += (await provider.GetAsync("item-" + i))?.Length ?? 0;
        }
        Assert.True(retainedBytes <= limit, $"Retained {retainedBytes} bytes with a {limit}-byte limit.");

        await provider.SetAsync("oversized", new byte[40], NewOptions());
        Assert.Null(await provider.GetAsync("oversized"));

        using var conditional = new MemoryCacheBackend(sizeLimit: limit);
        var full = new byte[limit];
        Assert.True(await conditional.TryAddAsync("full", full, NewOptions()));
        Assert.Equal(full, await conditional.GetAsync("full"));
        Assert.False(await conditional.TryAddAsync("over-capacity", [1], NewOptions()));
        Assert.Null(await conditional.GetAsync("over-capacity"));

        using var boundedCollections = new MemoryCacheBackend(sizeLimit: 16);
        await boundedCollections.CollectionAddAsync("col", "12345678", NewOptions());
        Assert.Equal(["12345678"], await boundedCollections.CollectionMembersAsync("col"));
        await boundedCollections.CollectionAddAsync("oversized-col", "12345678901234567890", NewOptions());
        Assert.Null(await boundedCollections.CollectionMembersAsync("oversized-col"));
        await boundedCollections.CollectionRemoveAsync("col", "12345678");
        Assert.Null(await boundedCollections.CollectionMembersAsync("col"));
    }

    [Fact]
    public async Task Concurrent_Reads_And_Striped_Cas_Across_Keys_Preserve_Consistency() {
        using var provider = new MemoryCacheBackend();
        const int stripes = 32;
        const int readers = 16;

        for (var s = 0; s < stripes; s++) {
            await provider.SetAsync("stripe-" + s, Bytes("v0"), NewOptions());
        }

        var writerTasks = Enumerable.Range(0, stripes).Select(s => Task.Run(async () => {
            var key = "stripe-" + s;
            var expected = Bytes("v0");
            for (var round = 1; round <= 20; round++) {
                var next = Bytes("v" + round);
                Assert.True(await provider.TryReplaceAsync(key, expected, next, NewOptions()));
                expected = next;
            }
        }));

        var readerTasks = Enumerable.Range(0, readers).Select(r => Task.Run(async () => {
            for (var iter = 0; iter < 50; iter++) {
                var key = "stripe-" + ((r + iter) % stripes);
                var value = await provider.GetAsync(key);
                Assert.NotNull(value);
                Assert.StartsWith("v", Encoding.UTF8.GetString(value!));
                await provider.RefreshAsync(key);
            }
        }));

        await Task.WhenAll(writerTasks.Concat(readerTasks)).WaitAsync(TimeSpan.FromSeconds(30));

        for (var s = 0; s < stripes; s++) {
            Assert.Equal(Bytes("v20"), await provider.GetAsync("stripe-" + s));
        }
    }

    [Fact]
    public async Task Empty_Byte_Array_RoundTrips_Safely_And_Disposed_Backend_Throws() {
        var provider = new MemoryCacheBackend();
        await provider.SetAsync("empty", Array.Empty<byte>(), NewOptions());
        var fetched = await provider.GetAsync("empty");
        Assert.NotNull(fetched);
        Assert.Empty(fetched!);

        provider.Dispose();
        provider.Dispose();

        Assert.Throws<ObjectDisposedException>(() => provider.Get("empty"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => provider.GetAsync("empty"));
    }

    [Fact]
    public async Task TryAdd_And_TryReplace_Reject_Oversized_And_Already_Expired_Entries_Without_Losing_Existing() {
        var time = new FakeTimeProvider(new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero));
        using var provider = new MemoryCacheBackend(time, sizeLimit: 16);

        // Oversized TryAdd returns false and leaves the key absent.
        Assert.False(await provider.TryAddAsync("k", new byte[32], NewOptions()));
        Assert.Null(await provider.GetAsync("k"));

        // Valid TryAdd succeeds; oversized TryReplace returns false and preserves the existing value.
        var initial = new byte[8];
        initial[0] = 0x2A;
        Assert.True(await provider.TryAddAsync("k", initial, NewOptions()));
        Assert.False(await provider.TryReplaceAsync("k", initial, new byte[32], NewOptions()));
        Assert.Equal(initial, await provider.GetAsync("k"));

        // Already-expired replacement fails admission and preserves the previous valid entry.
        var expired = new CacheEntryOptions { AbsoluteExpiration = time.GetUtcNow().AddTicks(-1) };
        Assert.False(await provider.TryReplaceAsync("k", initial, new byte[4], expired));
        Assert.Equal(initial, await provider.GetAsync("k"));

        // Already-expired TryAdd returns false instead of reporting admission.
        Assert.False(await provider.TryAddAsync("k-expired", new byte[4], expired));
        Assert.Null(await provider.GetAsync("k-expired"));

        // Unbounded backend also rejects already-expired TryReplace without evicting the existing value.
        using var unbounded = new MemoryCacheBackend(time);
        Assert.True(await unbounded.TryAddAsync("k", initial, NewOptions()));
        Assert.False(await unbounded.TryReplaceAsync("k", initial, new byte[4], expired));
        Assert.Equal(initial, await unbounded.GetAsync("k"));
    }

    [Fact]
    public async Task Unbounded_TryReplaceAsync_WhenClockAdvancesDuringAdmission_RestoresPreviousEntry() {
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new SteppingTimeProvider(t0, advanceAfterCalls: 3, step: TimeSpan.FromSeconds(2));
        using var provider = new MemoryCacheBackend(clock);

        var initial = new byte[] { 1, 2, 3 };
        Assert.True(await provider.TryAddAsync("k", initial, new CacheEntryOptions {
            AbsoluteExpiration = t0 + TimeSpan.FromMinutes(10),
        }));

        clock.EnableStep();
        Assert.False(await provider.TryReplaceAsync("k", initial, new byte[] { 9, 9 }, new CacheEntryOptions {
            AbsoluteExpiration = t0 + TimeSpan.FromSeconds(1),
        }));
        Assert.Equal(initial, await provider.GetAsync("k"));
    }

    [Theory]
    [InlineData(null, 1, 2)]
    [InlineData(16L, 1, 2)]
    [InlineData(null, 4, 4)]
    [InlineData(16L, 4, 4)]
    public async Task Failed_Replace_Does_Not_Rearm_Previous_Sliding_Window(long? limit, int slidingSeconds, int readAtSeconds) {
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new SteppingTimeProvider(t0, advanceAfterCalls: 4, step: TimeSpan.FromSeconds(2));
        using var provider = new MemoryCacheBackend(clock, limit);
        var initial = Bytes("previous");
        await provider.SetAsync("k", initial, new() { SlidingExpiration = TimeSpan.FromSeconds(slidingSeconds) });

        clock.EnableStep();
        Assert.False(await provider.TryReplaceAsync("k", initial, Bytes("next"), new() {
            AbsoluteExpiration = t0 + TimeSpan.FromSeconds(1),
        }));
        clock.MoveTo(t0 + TimeSpan.FromSeconds(readAtSeconds));

        Assert.Null(await provider.GetAsync("k"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(16L)]
    public async Task Failed_Replace_Preserves_Live_Value_That_Can_Slide_Until_Absolute_Deadline(long? limit) {
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new SteppingTimeProvider(t0, advanceAfterCalls: 4, step: TimeSpan.FromSeconds(2));
        using var provider = new MemoryCacheBackend(clock, limit);
        var initial = Bytes("previous");
        await provider.SetAsync("k", initial, new() {
            SlidingExpiration = TimeSpan.FromSeconds(4),
            AbsoluteExpiration = t0 + TimeSpan.FromSeconds(7),
        });

        clock.EnableStep();
        Assert.False(await provider.TryReplaceAsync("k", initial, Bytes("next"), new() {
            AbsoluteExpiration = t0 + TimeSpan.FromSeconds(1),
        }));

        clock.MoveTo(t0 + TimeSpan.FromSeconds(3));
        Assert.Equal(initial, await provider.GetAsync("k"));

        clock.MoveTo(t0 + TimeSpan.FromSeconds(6));
        Assert.Equal(initial, await provider.GetAsync("k"));

        clock.MoveTo(t0 + TimeSpan.FromSeconds(7));
        Assert.Null(await provider.GetAsync("k"));
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, -1)]
    [InlineData(false, 0)]
    [InlineData(false, -1)]
    public async Task Invalid_Durations_Throw_On_Hits_And_Misses(bool sliding, long ticks) {
        var clock = new FakeTimeProvider();
        using var cache = new MemoryCacheBackend(clock);
        await cache.SetAsync("hit", [1], NewOptions());
        var duration = TimeSpan.FromTicks(ticks);
        var options = new CacheEntryOptions {
            AbsoluteExpiration = clock.GetUtcNow(),
            SlidingExpiration = sliding ? duration : null,
            AbsoluteExpirationRelativeToNow = sliding ? null : duration,
        };
        var param = sliding ? nameof(options.SlidingExpiration) : nameof(options.AbsoluteExpirationRelativeToNow);

        Assert.Throws<ArgumentOutOfRangeException>(param, () => cache.Set("hit", [2], options));
        foreach (var key in new[] { "hit", "miss" }) {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(param, () => cache.SetAsync(key, [2], options));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(param, () => cache.TryAddAsync(key, [2], options));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(param, () => cache.TryReplaceAsync(key, [2], [3], options));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(param, () => cache.CollectionAddAsync(key, "new", options));
        }

        Assert.Equal(new byte[] { 1 }, cache.Get("hit"));
        Assert.Null(cache.Get("miss"));
        Assert.Null(await cache.CollectionMembersAsync("miss"));
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(16L, -1)]
    public async Task Expired_Absolute_Deadline_Deletes_On_Set_And_Leaves_An_Existing_Set_Intact(long? limit, long ticks) {
        var clock = new FakeTimeProvider();
        using var cache = new MemoryCacheBackend(clock, limit);
        cache.Set("sync", [1], NewOptions());
        await cache.SetAsync("async", [2], NewOptions());
        await cache.CollectionAddAsync("set", "old", NewOptions());
        var expired = new CacheEntryOptions { AbsoluteExpiration = clock.GetUtcNow().AddTicks(ticks) };

        cache.Set("sync", [9], expired);
        await cache.SetAsync("async", [9], expired);
        await cache.CollectionAddAsync("set", "new", expired);
        await cache.CollectionAddAsync("absent", "new", expired);

        Assert.Null(cache.Get("sync"));
        Assert.Null(await cache.GetAsync("async"));
        Assert.Equal(["old"], await cache.CollectionMembersAsync("set"));
        Assert.Null(await cache.CollectionMembersAsync("absent"));
    }

    [Fact]
    public async Task Expired_Compare_And_Write_Leaves_The_Prior_Absolute_Deadline_Intact() {
        var clock = new FakeTimeProvider();
        using var cache = new MemoryCacheBackend(clock);
        var originalDeadline = clock.GetUtcNow().AddSeconds(3);
        await cache.SetAsync("key", [1], new() { AbsoluteExpiration = originalDeadline });
        clock.Advance(TimeSpan.FromSeconds(2));
        var expired = new CacheEntryOptions { AbsoluteExpiration = clock.GetUtcNow() };

        Assert.False(await cache.TryAddAsync("key", [2], expired));
        Assert.False(await cache.TryReplaceAsync("key", [1], [2], expired));
        Assert.Equal(new byte[] { 1 }, await cache.GetAsync("key"));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(await cache.GetAsync("key"));
    }

    [Fact]
    public async Task CollectionAddAsync_WithInvalidOptions_ThrowsWithoutMutatingCachedSet() {
        using var provider = new MemoryCacheBackend();
        await provider.CollectionAddAsync("items", "initial", NewOptions());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            provider.CollectionAddAsync("items", "should-not-stick", new CacheEntryOptions {
                SlidingExpiration = TimeSpan.Zero,
            }));

        Assert.Equal(["initial"], await provider.CollectionMembersAsync("items"));
    }

    [Fact]
    public async Task Unbounded_Collection_Mutations_Update_In_Place_Under_Stripe_Lock() {
        using var provider = new MemoryCacheBackend();
        await provider.CollectionAddAsync("items", "a", NewOptions());
        await provider.CollectionAddAsync("items", "b", NewOptions());
        await provider.CollectionAddAsync("items", "c", NewOptions());

        var members = await provider.CollectionMembersAsync("items");
        Assert.NotNull(members);
        Assert.Equal(["a", "b", "c"], members!.OrderBy(x => x).ToArray());

        await provider.CollectionRemoveAsync("items", "b");
        Assert.Equal(["a", "c"], (await provider.CollectionMembersAsync("items"))!.OrderBy(x => x).ToArray());

        await provider.CollectionRemoveAsync("items", new[] { "a", "c" });
        Assert.Null(await provider.CollectionMembersAsync("items"));
    }


    private static MemoryCacheBackend CreateProvider() => new();

    private static CacheEntryOptions NewOptions() {
        return new() { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5) };
    }

    private static byte[] Bytes(string value) { return Encoding.UTF8.GetBytes(value); }

    private sealed class SteppingTimeProvider(DateTimeOffset start, int advanceAfterCalls, TimeSpan step) : TimeProvider
    {
        private DateTimeOffset _now = start;
        private int _calls;
        private bool _armed;

        public void EnableStep() {
            _armed = true;
            _calls = 0;
        }

        public void MoveTo(DateTimeOffset now) {
            _now = now;
            _armed = false;
        }

        public override DateTimeOffset GetUtcNow() {
            if (_armed && ++_calls >= advanceAfterCalls) {
                return _now + step;
            }
            return _now;
        }
    }
}
