using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Caching.Skeleton;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Entity.Repository;
using Schemata.Mapping.Skeleton;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Resource.Foundation.Handlers;
using Schemata.Resource.Skeleton.Commands;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Resource.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class ResourceWriteIdempotencyPipelineAdvisorShould
{
    private static readonly Guid Timestamp = Guid.Parse("0f8fad5b-d9cb-469f-a666-085b969149fb");

    private static string WeakTag(Guid timestamp) {
        return $"W/\"{
            Convert.ToBase64String(timestamp.ToByteArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_')
        }\"";
    }

    private static string Hash<T>(T request) {
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request)));
    }

    private static byte[] Done<T>(string hash, T payload) {
        return JsonSerializer.SerializeToUtf8Bytes(new { Kind = "DONE", Hash = hash, Payload = payload });
    }

    private static byte[] Pending(string hash) {
        return JsonSerializer.SerializeToUtf8Bytes(new { Kind = "PENDING", PayloadHash = hash });
    }

    private static Request CreateRequest() {
        return new() { DisplayName = "primary", RequestId = "req-1" };
    }

    private static Detail MappedDetail() {
        return new() {
            CanonicalName = "tenants/t1/hosts/h1",
            Timestamp     = Timestamp,
        };
    }

    [Fact]
    public async Task Create_FinalizedHit_ReplaysCachedDetail_WithoutRunningHandler() {
        var request = CreateRequest();
        var cached  = new Detail { CanonicalName = "tenants/t1/hosts/h9" };
        var cache   = new Mock<ICacheProvider>();
        cache.Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(Done(Hash(request), cached));

        var (repository, mapper) = CreateDoubles(MappedDetail());
        var owner = CreateMutation();
        using var services = BuildServices(cache, repository, mapper, owner: owner);

        var result = await DispatchCreateAsync(services, request);

        Assert.NotNull(result.Detail);
        Assert.Equal("tenants/t1/hosts/h9", result.Detail.CanonicalName);
        owner.Verify(o => o.CreateAsync(It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()), Times.Never);
        mapper.Verify(m => m.Map<Request, Entity>(It.IsAny<Request>()), Times.Never);
        cache.Verify(c => c.TryAddAsync(
                         It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
                         It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Update_FinalizedHit_ReplaysCachedDetail_WithoutRunningHandler() {
        var request = CreateRequest();
        var cached  = new Detail { CanonicalName = "tenants/t1/hosts/h9" };
        var cache   = new Mock<ICacheProvider>();
        cache.Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(Done(Hash(request), cached));

        var (repository, mapper) = CreateDoubles(MappedDetail());
        var owner = CreateMutation();
        using var services = BuildServices(cache, repository, mapper, owner: owner);

        var result = await DispatchUpdateAsync(services, "tenants/t1/hosts/e1", request);

        Assert.NotNull(result.Detail);
        Assert.Equal("tenants/t1/hosts/h9", result.Detail.CanonicalName);
        repository.Verify(r => r.SingleOrDefaultAsync(
                              It.IsAny<Func<IQueryable<Entity>, IQueryable<Entity>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()), Times.Never);
        owner.Verify(o => o.UpdateAsync(
                         It.IsAny<Entity>(),
                         It.IsAny<IUnitOfWork?>(),
                         It.IsAny<Operations>(),
                         It.IsAny<CancellationToken>()), Times.Never);
        mapper.Verify(m => m.Map<Entity, Detail>(It.IsAny<Entity>()), Times.Never);
        cache.Verify(c => c.TryAddAsync(
                         It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
                         It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Create_ConcurrentReservation_WaitsForFinalizedResult_AndReplaysIt() {
        var request = CreateRequest();
        var cache   = new Mock<ICacheProvider>();
        cache.SetupSequence(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(Pending(Hash(request)))
             .ReturnsAsync(Pending(Hash(request)))
             .ReturnsAsync(Done(Hash(request), new Detail { CanonicalName = "tenants/t1/hosts/h9" }));
        cache.Setup(c => c.TryAddAsync(
                  It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
                  It.IsAny<CancellationToken>()))
             .ReturnsAsync(false);

        var (repository, mapper) = CreateDoubles(MappedDetail());
        var owner = CreateMutation();
        using var services = BuildServices(cache, repository, mapper, owner: owner);

        var result = await DispatchCreateAsync(services, request);

        Assert.NotNull(result.Detail);
        Assert.Equal("tenants/t1/hosts/h9", result.Detail.CanonicalName);
        owner.Verify(o => o.CreateAsync(It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Create_ConcurrentReservation_WithoutFinalizedResult_ThrowsAborted() {
        var request = CreateRequest();
        var cache   = new Mock<ICacheProvider>();
        cache.Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(Pending(Hash(request)));
        cache.Setup(c => c.TryAddAsync(
                  It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
                  It.IsAny<CancellationToken>()))
             .ReturnsAsync(false);

        var (repository, mapper) = CreateDoubles(MappedDetail());
        var owner = CreateMutation();
        using var services = BuildServices(cache, repository, mapper,
            options: new() { IdempotencyPendingWait = TimeSpan.Zero }, owner: owner);

        await Assert.ThrowsAsync<AbortedException>(() => DispatchCreateAsync(services, request));

        owner.Verify(o => o.CreateAsync(It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Create_SameRequestDifferentPayload_FailsValidation() {
        var request = CreateRequest();
        var cache   = new Mock<ICacheProvider>();
        cache.Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(Done("0123456789ABCDEF", new Detail { CanonicalName = "tenants/t1/hosts/h9" }));

        var (repository, mapper) = CreateDoubles(MappedDetail());
        var owner = CreateMutation();
        using var services = BuildServices(cache, repository, mapper, owner: owner);

        var exception = await Assert.ThrowsAsync<ValidationException>(() => DispatchCreateAsync(services, request));

        var violation = Assert.Single((exception.Details ?? []).OfType<BadRequestDetail>().SelectMany(d => d.FieldViolations ?? []));
        Assert.Equal("request_id", violation.Field);
        Assert.Equal(ErrorReasons.RequestIdPayloadMismatch, violation.Reason);
        owner.Verify(o => o.CreateAsync(It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Create_ConcurrentDifferentPayload_FailsValidation_WithoutWaitingForTheWinner() {
        var request = CreateRequest();
        var cache   = new Mock<ICacheProvider>();
        cache.Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(Pending("0123456789ABCDEF"));
        cache.Setup(c => c.TryAddAsync(
                  It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
                  It.IsAny<CancellationToken>()))
             .ReturnsAsync(false);

        var (repository, mapper) = CreateDoubles(MappedDetail());
        var owner = CreateMutation();
        using var services = BuildServices(cache, repository, mapper,
            options: new() { IdempotencyPendingWait = TimeSpan.Zero }, owner: owner);

        var exception = await Assert.ThrowsAsync<ValidationException>(() => DispatchCreateAsync(services, request));

        var violation = Assert.Single((exception.Details ?? []).OfType<BadRequestDetail>().SelectMany(d => d.FieldViolations ?? []));
        Assert.Equal("request_id", violation.Field);
        Assert.Equal(ErrorReasons.RequestIdPayloadMismatch, violation.Reason);
        owner.Verify(o => o.CreateAsync(It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Create_FirstRequest_ReservesPendingRecord_ThenCommitsShapedDetail() {
        var request  = CreateRequest();
        var store    = new Dictionary<string, byte[]>();
        var reserved = new List<(string Key, byte[] Value, CacheEntryOptions Options)>();
        var replaced = new List<(string Key, byte[] Expected, byte[] Replacement, CacheEntryOptions Options)>();
        var cache    = StatefulCache(store, reserved, replaced);

        var (repository, mapper) = CreateDoubles(MappedDetail());
        using var services = BuildServices(cache, repository, mapper);

        var result = await DispatchCreateAsync(services, request);

        var reservation = Assert.Single(reserved);
        Assert.Equal("PENDING", Kind(reservation.Value));
        Assert.Equal("DONE", Kind(store[reservation.Key]));
        Assert.Equal(reservation.Value, Assert.Single(replaced).Expected);
        Assert.Equal(reservation.Key, replaced[0].Key);

        var record = JsonDocument.Parse(reservation.Value).RootElement;
        Assert.Equal(Hash(request), record.GetProperty("PayloadHash").GetString());
        Assert.Equal(string.Empty, record.GetProperty("CanonicalName").GetString());

        // The commit runs behind the detail shaping, so the cached payload carries the
        // Parent and ETag the response family already applied.
        var payload = JsonDocument.Parse(store[reservation.Key]).RootElement.GetProperty("Payload");
        Assert.Equal("tenants/t1", payload.GetProperty("Parent").GetString());
        Assert.Equal(WeakTag(Timestamp), payload.GetProperty("EntityTag").GetString());
        Assert.NotNull(result.Detail);
        Assert.Equal("tenants/t1", result.Detail.Parent);
    }

    [Fact]
    public async Task Update_FirstRequest_ReservesPendingRecord_ThenCommitsShapedDetail() {
        var request  = CreateRequest();
        var store    = new Dictionary<string, byte[]>();
        var reserved = new List<(string Key, byte[] Value, CacheEntryOptions Options)>();
        var replaced = new List<(string Key, byte[] Expected, byte[] Replacement, CacheEntryOptions Options)>();
        var cache    = StatefulCache(store, reserved, replaced);

        var (repository, mapper) = CreateDoubles(MappedDetail());
        using var services = BuildServices(cache, repository, mapper);

        var result = await DispatchUpdateAsync(services, "tenants/t1/hosts/e1", request);

        var reservation = Assert.Single(reserved);
        var record = JsonDocument.Parse(reservation.Value).RootElement;
        // Target = envelope.Name: the addressed URI target partitions the key, so the inner
        // request's null name fields cannot alias two different targets onto one key.
        Assert.Equal("tenants/t1/hosts/e1", record.GetProperty("CanonicalName").GetString());
        Assert.Equal("Update", record.GetProperty("Operation").GetString());

        Assert.Equal("DONE", Kind(store[reservation.Key]));
        var payload = JsonDocument.Parse(store[reservation.Key]).RootElement.GetProperty("Payload");
        Assert.Equal("tenants/t1", payload.GetProperty("Parent").GetString());
        Assert.Equal(WeakTag(Timestamp), payload.GetProperty("EntityTag").GetString());
        Assert.NotNull(result.Detail);
        Assert.Equal("tenants/t1", result.Detail.Parent);
    }

    [Fact]
    public async Task Create_CommitSwapLosesReservation_FallsBackToFreeSlotWrite() {
        var request  = CreateRequest();
        var store    = new Dictionary<string, byte[]>();
        var reserved = new List<(string Key, byte[] Value, CacheEntryOptions Options)>();
        var replaced = new List<(string Key, byte[] Expected, byte[] Replacement, CacheEntryOptions Options)>();
        var cache    = new Mock<ICacheProvider>();
        cache.Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync((string key, CancellationToken _) => store.TryGetValue(key, out var value) ? value : null);
        cache.Setup(c => c.TryAddAsync(
                  It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
                  It.IsAny<CancellationToken>()))
             .Callback((string key, byte[] value, CacheEntryOptions options, CancellationToken _) => {
                  if (store.TryAdd(key, value)) {
                      reserved.Add((key, value, options));
                  }
              })
             .ReturnsAsync(true);
        cache.Setup(c => c.TryReplaceAsync(
                  It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
                  It.IsAny<CancellationToken>()))
             .ReturnsAsync(false);

        var (repository, mapper) = CreateDoubles(MappedDetail());
        using var services = BuildServices(cache, repository, mapper);

        var result = await DispatchCreateAsync(services, request);

        // The expired slot keeps its owner's value; the caller still gets its fresh result.
        // TryReplace fails (swapped=false), so the fallback TryAdd for DONE is also blocked
        // by store.TryAdd returning false (PENDING already occupies the slot). Only PENDING is recorded.
         Assert.Single(reserved);
         Assert.Equal("PENDING", Kind(reserved[0].Value));
        Assert.NotNull(result.Detail);
    }

    [Fact]
    public async Task Create_RequestWithoutRequestId_DispatchesWithoutCacheAccess() {
        var cache = new Mock<ICacheProvider>();

        var (repository, mapper) = CreateDoubles(MappedDetail());
        var owner = CreateMutation();
        using var services = BuildServices(cache, repository, mapper, owner: owner);

        var result = await DispatchCreateAsync(services, new() { DisplayName = "anonymous" });

        Assert.NotNull(result.Detail);
        Assert.Equal("tenants/t1/hosts/h1", result.Detail.CanonicalName);
        owner.Verify(o => o.CreateAsync(It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()), Times.Once);
        cache.Verify(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        cache.Verify(c => c.TryAddAsync(
                         It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
                         It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Update_IdempotencyKey_Partitions_On_The_Envelope_Target_Name() {
        // The addressed URI target is the only update key target: the same RequestId against two
        // targets reserves different keys, so A/B targets never cross-reserve.
        var keys  = new List<string>();
        var cache = new Mock<ICacheProvider>();
        cache.Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync((byte[]?)null);
        cache.Setup(c => c.TryAddAsync(
                  It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(), It.IsAny<CancellationToken>()))
             .Callback<string, byte[], CacheEntryOptions, CancellationToken>((key, _, _, _) => keys.Add(key))
             .ReturnsAsync(true);
        cache.Setup(c => c.TryReplaceAsync(
                  It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
                  It.IsAny<CancellationToken>()))
             .ReturnsAsync(true);

        var (repository, mapper) = CreateDoubles(MappedDetail());
        using var services = BuildServices(cache, repository, mapper);

        await DispatchUpdateAsync(services, "tenants/t1/hosts/e1", CreateRequest());
        await DispatchUpdateAsync(services, "tenants/t1/hosts/e2", CreateRequest());

        Assert.Equal(2, keys.Count);
        Assert.NotEqual(keys[0], keys[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Installed_Write_Replays_Shaped_Detail_Without_A_Second_Mutation(bool update) {
        var store    = new Dictionary<string, byte[]>();
        var reserved = new List<(string Key, byte[] Value, CacheEntryOptions Options)>();
        var replaced = new List<(string Key, byte[] Expected, byte[] Replacement, CacheEntryOptions Options)>();
        var cache    = StatefulCache(store, reserved, replaced);

        var (repository, mapper) = CreateDoubles(MappedDetail());
        var owner = CreateMutation();
        using var services = BuildServices(cache, repository, mapper, owner: owner);

        async Task<Detail?> SendAsync() => update
            ? (await DispatchUpdateAsync(services, "tenants/t1/hosts/e1", CreateRequest())).Detail
            : (await DispatchCreateAsync(services, CreateRequest())).Detail;

        const string tag = "W/\"W62PD8vZn0amZghblpFJ-w\"";
        var first = await SendAsync();
        Assert.NotNull(first);
        Assert.Equal("tenants/t1/hosts/h1", first.CanonicalName);
        Assert.Equal("tenants/t1", first.Parent);
        Assert.Equal(tag, first.EntityTag);

        using var committed = JsonDocument.Parse(Assert.Single(replaced).Replacement);
        var payload = committed.RootElement.GetProperty("Payload");
        Assert.Equal("tenants/t1", payload.GetProperty("Parent").GetString());
        Assert.Equal(tag, payload.GetProperty("EntityTag").GetString());

        var replay = await SendAsync();
        Assert.NotNull(replay);
        Assert.Equal("tenants/t1/hosts/h1", replay.CanonicalName);
        Assert.Equal("tenants/t1", replay.Parent);
        Assert.Equal(tag, replay.EntityTag);

        if (update) {
            owner.Verify(o => o.UpdateAsync(It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), Operations.Update, It.IsAny<CancellationToken>()), Times.Once);
        } else {
            owner.Verify(o => o.CreateAsync(It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Fact]
    public async Task ReserveAndCommit_ApplyConfiguredRetention() {
        var retention = TimeSpan.FromMinutes(90);
        var request   = CreateRequest();
        var store     = new Dictionary<string, byte[]>();
        var reserved  = new List<(string Key, byte[] Value, CacheEntryOptions Options)>();
        var replaced  = new List<(string Key, byte[] Expected, byte[] Replacement, CacheEntryOptions Options)>();
        var cache     = StatefulCache(store, reserved, replaced);

        var (repository, mapper) = CreateDoubles(MappedDetail());
        using var services = BuildServices(cache, repository, mapper,
            options: new() { IdempotencyRetention = retention });

        await DispatchCreateAsync(services, request);

        Assert.Equal(retention, Assert.Single(reserved).Options.AbsoluteExpirationRelativeToNow);
        Assert.Equal(retention, Assert.Single(replaced).Options.AbsoluteExpirationRelativeToNow);
    }

    [Fact]
    public async Task Outer_Identified_Create_With_Nested_Unwrapped_ForwardHandler_And_Rollback_Releases_Reservation() {
        var store    = new Dictionary<string, byte[]>();
        var reserved = new List<(string Key, byte[] Value, CacheEntryOptions Options)>();
        var replaced = new List<(string Key, byte[] Expected, byte[] Replacement, CacheEntryOptions Options)>();
        var cache    = StatefulCache(store, reserved, replaced);
        cache.Setup(c => c.TryRemoveAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync((string key, byte[] expected, CancellationToken _) => {
                 if (store.TryGetValue(key, out var existing) && existing.SequenceEqual(expected)) {
                     store.Remove(key);
                     return true;
                 }
                 return false;
             });

        var transaction = UnitOfWork();
        var (repository, mapper) = CreateDoubles(MappedDetail(), transaction);
        mapper.Setup(m => m.Map<Entity, Detail>(It.IsAny<Entity>())).Returns((Detail?)null);

        var forwardHandler = new Mock<IRequestHandler<ForwardInnerRequest, Detail>>();
        forwardHandler.Setup(h => h.HandleAsync(It.IsAny<ForwardInnerRequest>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                      .ReturnsAsync(new Detail { CanonicalName = "tenants/t1/hosts/forwarded" });

        var nestedForward = new Mock<IRequestPipelineAdvisor<CreateResourceRequest<Entity, Request, Detail>, CreateResultBase<Detail>>>();
        nestedForward.SetupGet(a => a.Order).Returns(ResourceIdempotencyPipelineAdvisor.DefaultOrder + 1);
        nestedForward.Setup(a => a.AdviseAsync(
                                It.IsAny<AdviceContext>(),
                                It.IsAny<CreateResourceRequest<Entity, Request, Detail>>(),
                                It.IsAny<RequestHandlerContinuation<CreateResultBase<Detail>>>(),
                                It.IsAny<CancellationToken>()))
                     .Returns<AdviceContext, CreateResourceRequest<Entity, Request, Detail>,
                              RequestHandlerContinuation<CreateResultBase<Detail>>, CancellationToken>(
                         async (ctx, req, next, ct) => {
                             var executor = ctx.ServiceProvider.GetRequiredService<IRequestExecutor>();
                             await executor.ExecuteAsync<ResourceMethodRequest<Entity, ForwardInnerRequest, Detail>, Detail>(
                                 new("forward", "tenants/t1/hosts/e1", new(), null), ctx, ct);
                             return await next(ct);
                         });

        using var services = BuildServices(cache, repository, mapper,
            configure: s => {
                s.AddSingleton(nestedForward.Object);
                s.AddSingleton(forwardHandler.Object);
                s.AddTransient<
                    IRequestHandler<ResourceMethodRequest<Entity, ForwardInnerRequest, Detail>, Detail>,
                    ResourceMethodForwardHandler<Entity, ForwardInnerRequest, Detail>>();
            });

        // Nested ResourceMethodForwardHandler runs without an idempotency wrap, then outer Create
        // fails pre-commit mapping and rolls back. The outer reservation must not be marked committed
        // by the nested forwarder and must be released cleanly.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => DispatchCreateAsync(services, new() { RequestId = "outer-forward-rollback", DisplayName = "outer" }));

        Assert.Single(reserved);
        Assert.Empty(replaced);
        Assert.Empty(store);
        cache.Verify(c => c.TryRemoveAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Once);
    }


    [Fact]
    public async Task Identified_Outer_Create_Isolates_Nested_Unidentified_NoWrite_And_Commits() {
        var store    = new Dictionary<string, byte[]>();
        var reserved = new List<(string Key, byte[] Value, CacheEntryOptions Options)>();
        var replaced = new List<(string Key, byte[] Expected, byte[] Replacement, CacheEntryOptions Options)>();
        var cache    = StatefulCache(store, reserved, replaced);

        var (repository, mapper) = CreateDoubles(MappedDetail());
        var owner = new Mock<IResourceMutation<Entity>>();
        var calls = 0;
        owner.Setup(o => o.CreateAsync(It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(() => ++calls == 1 ? MutationResult.NoWrite : MutationResult.Applied);

        var nestedTrigger = new Mock<IRequestPipelineAdvisor<CreateResourceRequest<Entity, Request, Detail>, CreateResultBase<Detail>>>();
        nestedTrigger.SetupGet(a => a.Order).Returns(ResourceIdempotencyPipelineAdvisor.DefaultOrder + 1);
        nestedTrigger.Setup(a => a.AdviseAsync(
                                It.IsAny<AdviceContext>(),
                                It.IsAny<CreateResourceRequest<Entity, Request, Detail>>(),
                                It.IsAny<RequestHandlerContinuation<CreateResultBase<Detail>>>(),
                                It.IsAny<CancellationToken>()))
                     .Returns<AdviceContext, CreateResourceRequest<Entity, Request, Detail>,
                              RequestHandlerContinuation<CreateResultBase<Detail>>, CancellationToken>(
                         async (ctx, req, next, ct) => {
                             if (req.Request.RequestId == "outer-id") {
                                 var executor = ctx.ServiceProvider.GetRequiredService<IRequestExecutor>();
                                 var nested = await executor.ExecuteAsync<
                                     CreateResourceRequest<Entity, Request, Detail>, CreateResultBase<Detail>>(
                                     new(new() { DisplayName = "unidentified" }, null), ctx, ct);
                                 Assert.Null(nested.Detail);
                             }

                             return await next(ct);
                         });

        using var services = BuildServices(cache, repository, mapper, owner: owner,
            configure: s => s.AddSingleton(nestedTrigger.Object));

        var result = await DispatchCreateAsync(services, new() { RequestId = "outer-id", DisplayName = "outer" });

        Assert.NotNull(result.Detail);
        Assert.Single(reserved);
        Assert.Single(replaced);
        Assert.Equal("DONE", Kind(Assert.Single(replaced).Replacement));
        cache.Verify(c => c.TryRemoveAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Create_NoWrite_FreesReservation_SoRetryReRunsHandler() {
        var request  = CreateRequest();
        var store    = new Dictionary<string, byte[]>();
        var reserved = new List<(string Key, byte[] Value, CacheEntryOptions Options)>();
        var replaced = new List<(string Key, byte[] Expected, byte[] Replacement, CacheEntryOptions Options)>();
        var cache    = StatefulCache(store, reserved, replaced);

        var (repository, mapper) = CreateDoubles(MappedDetail());
        var owner = new Mock<IResourceMutation<Entity>>();
        owner.Setup(o => o.CreateAsync(It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(MutationResult.NoWrite);
        using var services = BuildServices(cache, repository, mapper, owner: owner);

        var first = await DispatchCreateAsync(services, request);
        var retry = await DispatchCreateAsync(services, request);

        Assert.Null(first.Detail);
        Assert.Null(retry.Detail);
        owner.Verify(o => o.CreateAsync(It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        Assert.Equal(2, reserved.Count);
        Assert.Empty(replaced);
        Assert.Empty(store);
    }

    [Fact]
    public async Task Update_NoWrite_FreesReservation_SoRetryReRunsHandler() {
        var request  = CreateRequest();
        var store    = new Dictionary<string, byte[]>();
        var reserved = new List<(string Key, byte[] Value, CacheEntryOptions Options)>();
        var replaced = new List<(string Key, byte[] Expected, byte[] Replacement, CacheEntryOptions Options)>();
        var cache    = StatefulCache(store, reserved, replaced);

        var (repository, mapper) = CreateDoubles(MappedDetail());
        var owner = new Mock<IResourceMutation<Entity>>();
        owner.Setup(o => o.UpdateAsync(
                    It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), It.IsAny<Operations>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(MutationResult.NoWrite);
        using var services = BuildServices(cache, repository, mapper, owner: owner);

        var first = await DispatchUpdateAsync(services, "tenants/t1/hosts/e1", request);
        var retry = await DispatchUpdateAsync(services, "tenants/t1/hosts/e1", request);

        Assert.Null(first.Detail);
        Assert.Null(retry.Detail);
        owner.Verify(o => o.UpdateAsync(
                         It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), It.IsAny<Operations>(),
                         It.IsAny<CancellationToken>()), Times.Exactly(2));
        Assert.Equal(2, reserved.Count);
        Assert.Empty(replaced);
        Assert.Empty(store);
    }

    [Fact]
    public async Task Create_PreCommitMappingFailure_RollsBack_AndReleasesReservation_SoRetryReRuns() {
        var request  = CreateRequest();
        var store    = new Dictionary<string, byte[]>();
        var reserved = new List<(string Key, byte[] Value, CacheEntryOptions Options)>();
        var replaced = new List<(string Key, byte[] Expected, byte[] Replacement, CacheEntryOptions Options)>();
        var cache    = StatefulCache(store, reserved, replaced);

        var transaction = UnitOfWork();
        var (repository, mapper) = CreateDoubles(MappedDetail(), transaction);
        mapper.Setup(m => m.Map<Entity, Detail>(It.IsAny<Entity>())).Returns((Detail?)null);
        var owner = CreateMutation();
        using var services = BuildServices(cache, repository, mapper, owner: owner);

        await Assert.ThrowsAsync<InvalidOperationException>(() => DispatchCreateAsync(services, request));

        // The detail mapping failed before the provider commit, the unit of work rolled back, and
        // the confirmed rollback released the reservation: the key is free again and a retry
        // re-runs the handler instead of waiting out the pending window.
        Assert.Empty(store);
        Assert.Empty(replaced);

        mapper.Setup(m => m.Map<Entity, Detail>(It.IsAny<Entity>())).Returns(MappedDetail());

        var retry = await DispatchCreateAsync(services, request);
        Assert.NotNull(retry.Detail);
        owner.Verify(o => o.CreateAsync(It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Create_LostCommitAcknowledgement_KeepsReservationPending() {
        var request  = CreateRequest();
        var store    = new Dictionary<string, byte[]>();
        var reserved = new List<(string Key, byte[] Value, CacheEntryOptions Options)>();
        var replaced = new List<(string Key, byte[] Expected, byte[] Replacement, CacheEntryOptions Options)>();
        var cache    = StatefulCache(store, reserved, replaced);

        var transaction = UnitOfWork(lostCommitAcknowledgement: true);
        var (repository, mapper) = CreateDoubles(MappedDetail(), transaction);
        var owner = CreateMutation();
        using var services = BuildServices(cache, repository, mapper, owner: owner);

        await Assert.ThrowsAsync<InvalidOperationException>(() => DispatchCreateAsync(services, request));

        var reservation = Assert.Single(reserved);
        Assert.Equal("PENDING", Kind(store[reservation.Key]));
        Assert.Empty(replaced);
        cache.Verify(c => c.TryRemoveAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Never);
        owner.Verify(o => o.CreateAsync(It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Create_FailureAfterTheCommit_KeepsReservationPending_WithoutAnyRemoval() {
        var request  = CreateRequest();
        var store    = new Dictionary<string, byte[]>();
        var reserved = new List<(string Key, byte[] Value, CacheEntryOptions Options)>();
        var replaced = new List<(string Key, byte[] Expected, byte[] Replacement, CacheEntryOptions Options)>();
        var cache    = StatefulCache(store, reserved, replaced);

        var transaction = UnitOfWork();
        var (repository, mapper) = CreateDoubles(MappedDetail(), transaction);
        var owner = CreateMutation();
        using var services = BuildServices(cache, repository, mapper, owner: owner,
            configure: advisorServices => advisorServices.AddSingleton<
                IRequestPipelineAdvisor<CreateResourceRequest<Entity, Request, Detail>, CreateResultBase<Detail>>>(
                new ThrowingAfterResponseAdvisor()));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => DispatchCreateAsync(services, request));

        // The failure happened after the provider transaction completed: the reservation stays
        // pending as the unfinalized record and is never removed, so a retry inside the retention
        // window cannot repeat the write.
        var reservation = Assert.Single(reserved);
        Assert.Equal("PENDING", Kind(store[reservation.Key]));
        cache.Verify(c => c.TryRemoveAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Never);
        owner.Verify(o => o.CreateAsync(It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Update_ReleasedReservation_ReturnsAWaiterToTheReserveRace_WhereOnlyTheWinnerExecutes() {
        var request = CreateRequest();
        var hash    = Hash(request);
        var cache   = new Mock<ICacheProvider>();

        // Another attempt holds a matching pending reservation, then releases it; the waiter sees
        // the slot vanish and wins the re-opened reserve race.
        cache.SetupSequence(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(Pending(hash))
             .ReturnsAsync(Pending(hash))
             .ReturnsAsync((byte[]?)null);
        cache.SetupSequence(c => c.TryAddAsync(
                  It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
                  It.IsAny<CancellationToken>()))
             .ReturnsAsync(false)
             .ReturnsAsync(true);
        cache.Setup(c => c.TryReplaceAsync(
                  It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
                  It.IsAny<CancellationToken>()))
             .ReturnsAsync(true);

        var (repository, mapper) = CreateDoubles(MappedDetail());
        var owner = CreateMutation();
        using var services = BuildServices(cache, repository, mapper, owner: owner);

        var result = await DispatchUpdateAsync(services, "tenants/t1/hosts/e1", request);

        // The waiter never takes a missing slot for a replay: after the release it re-reserves and,
        // as the winner, executes the dispatch exactly once.
        Assert.NotNull(result.Detail);
        owner.Verify(o => o.UpdateAsync(
                         It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), It.IsAny<Operations>(),
                         It.IsAny<CancellationToken>()), Times.Once);
        cache.Verify(c => c.TryAddAsync(
                         It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
                         It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Create_SettlementRemoval_CannotDeleteAnotherOwnersReservation() {
        var request  = CreateRequest();
        var store    = new Dictionary<string, byte[]>();
        var reserved = new List<(string Key, byte[] Value, CacheEntryOptions Options)>();
        var replaced = new List<(string Key, byte[] Expected, byte[] Replacement, CacheEntryOptions Options)>();
        var cache    = StatefulCache(store, reserved, replaced);

        var (repository, mapper) = CreateDoubles(MappedDetail());
        var owner = new Mock<IResourceMutation<Entity>>();
        owner.Setup(o => o.CreateAsync(It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()))
             .Callback(() => {
                 // Between this attempt's reserve and its no-write settlement the entry expired and
                 // another attempt reserved the same key with its own bytes.
                 store[reserved[0].Key] = Pending("0123456789ABCDEF");
             })
             .ReturnsAsync(MutationResult.NoWrite);
        using var services = BuildServices(cache, repository, mapper, owner: owner);

        var result = await DispatchCreateAsync(services, request);

        // The release is a compare-and-swap on this attempt's exact reservation bytes: another
        // owner's reservation is left untouched.
        Assert.Null(result.Detail);
        Assert.Equal("PENDING", Kind(store[reserved[0].Key]));
        Assert.Equal("0123456789ABCDEF", JsonDocument.Parse(store[reserved[0].Key]).RootElement.GetProperty("PayloadHash").GetString());
    }

    private sealed class ThrowingAfterResponseAdvisor
        : IRequestPipelineAdvisor<CreateResourceRequest<Entity, Request, Detail>, CreateResultBase<Detail>>
    {
        public int Order => ResourceDetailResponsePipelineAdvisor.DefaultOrder + 1;

        public async Task<CreateResultBase<Detail>> AdviseAsync(
            AdviceContext                                                   ctx,
            CreateResourceRequest<Entity, Request, Detail>                  request,
            RequestHandlerContinuation<CreateResultBase<Detail>>            next,
            CancellationToken                                               ct
        ) {
            // Runs inside the mutation: by the time this after segment unwinds, the provider
            // transaction has completed and the wrap's commit evidence is stamped.
            _ = await next(ct);
            throw new InvalidOperationException("response stage failed after the commit");
        }
    }

    #region Helpers

    private static string? Kind(byte[] value) {
        return JsonDocument.Parse(value).RootElement.GetProperty("Kind").GetString();
    }

    private static Mock<ICacheProvider> StatefulCache(
        Dictionary<string, byte[]>                                              store,
        List<(string Key, byte[] Value, CacheEntryOptions Options)>             reserved,
        List<(string Key, byte[] Expected, byte[] Replacement, CacheEntryOptions Options)> replaced
    ) {
        var cache = new Mock<ICacheProvider>();
        cache.Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync((string key, CancellationToken _) => store.TryGetValue(key, out var value) ? value : null);
        cache.Setup(c => c.TryAddAsync(
                  It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
                  It.IsAny<CancellationToken>()))
             .Callback((string key, byte[] value, CacheEntryOptions options, CancellationToken _) => {
                  if (store.TryAdd(key, value)) {
                      reserved.Add((key, value, options));
                  }
              })
             .ReturnsAsync(true);
        cache.Setup(c => c.TryReplaceAsync(
                  It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
                  It.IsAny<CancellationToken>()))
             .Callback((string key, byte[] expected, byte[] replacement, CacheEntryOptions options,
                        CancellationToken _) => replaced.Add((key, expected, replacement, options)))
             .ReturnsAsync((string key, byte[] expected, byte[] replacement, CacheEntryOptions _,
                            CancellationToken _) => {
                  if (!store.TryGetValue(key, out var current) || !current.SequenceEqual(expected)) {
                      return false;
                  }

                  store[key] = replacement;
                  return true;
              });
        cache.Setup(c => c.TryRemoveAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync((string key, byte[] expected, CancellationToken _) =>
                 store.TryGetValue(key, out var current) && current.SequenceEqual(expected) && store.Remove(key));
        return cache;
    }

    /// <summary>
    ///     A unit-of-work mock honoring the repository contract's settlement timing: commit runs the
    ///     registered commit sinks, disposal without commit runs the rollback sinks. Lets the tests
    ///     observe which completion evidence the handler-owned path produces.
    /// </summary>
    private static Mock<IUnitOfWork> UnitOfWork(bool lostCommitAcknowledgement = false) {
        var transaction = new Mock<IUnitOfWork>();
        var committed   = new List<Func<CancellationToken, Task>>();
        var rollbacks   = new List<Action>();
        var completed   = false;
        transaction.Setup(t => t.AddCommitSink(It.IsAny<int>(), It.IsAny<Func<CancellationToken, Task>>()))
                   .Callback<int, Func<CancellationToken, Task>>((_, sink) => committed.Add(sink));
        transaction.Setup(t => t.AddRollbackSink(It.IsAny<Action>()))
                   .Callback<Action>(rollbacks.Add);
        transaction.Setup(t => t.CommitAsync(It.IsAny<CancellationToken>()))
                   .Callback(() => {
                       if (lostCommitAcknowledgement) {
                           completed = true;
                           throw new InvalidOperationException("lost commit acknowledgement");
                       }

                       foreach (var sink in committed.ToArray()) {
                           sink(CancellationToken.None).GetAwaiter().GetResult();
                       }

                       completed = true;
                   })
                   .Returns(Task.CompletedTask);
        transaction.Setup(t => t.DisposeAsync())
                   .Callback(() => {
                       if (completed) {
                           return;
                       }

                       completed = true;
                       foreach (var reset in rollbacks) {
                           reset();
                       }
                   })
                   .Returns(ValueTask.CompletedTask);
        return transaction;
    }

    private static (Mock<IRepository<Entity>> Repository, Mock<ISimpleMapper> Mapper) CreateDoubles(Detail detail, Mock<IUnitOfWork>? transaction = null) {
        var repository = new Mock<IRepository<Entity>>();
        repository.Setup(r => r.Begin(null)).Returns(() => transaction?.Object ?? UnitOfWork().Object);
        repository.Setup(r => r.SingleOrDefaultAsync(
                              It.IsAny<Func<IQueryable<Entity>, IQueryable<Entity>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns(new ValueTask<Entity?>(new Entity { Name = "e1", CanonicalName = "tenants/t1/hosts/e1" }));

        var mapper = new Mock<ISimpleMapper>();
        mapper.Setup(m => m.Map<Request, Entity>(It.IsAny<Request>()))
              .Returns(new Entity { Name = "e1", CanonicalName = "tenants/t1/hosts/e1" });
        mapper.Setup(m => m.Map<Entity, Detail>(It.IsAny<Entity>()))
              .Returns(detail);

        return (repository, mapper);
    }

    private static Mock<IResourceMutation<Entity>> CreateMutation() {
        var mutation = new Mock<IResourceMutation<Entity>>();
        mutation.Setup(m => m.CreateAsync(It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(MutationResult.Applied);
        mutation.Setup(m => m.UpdateAsync(
                    It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), It.IsAny<Operations>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(MutationResult.Applied);
        return mutation;
    }

    private static ServiceProvider BuildServices(
        Mock<ICacheProvider> cache,
        Mock<IRepository<Entity>> repository,
        Mock<ISimpleMapper> mapper,
        SchemataResourceOptions? options = null,
        Mock<IResourceMutation<Entity>>? owner = null,
        Action<ServiceCollection>? configure = null
    ) {
        var services = new ServiceCollection();
        services.AddSingleton(cache.Object);
        services.AddSingleton(repository.Object);
        services.AddSingleton(mapper.Object);
        services.AddSingleton((owner ?? CreateMutation()).Object);
        if (options is not null) {
            services.AddSingleton<IOptions<SchemataResourceOptions>>(Options.Create(options));
        }

        var schemata = new SchemataOptions();
        ResourceRegistry.GetOrAdd(schemata, services).Add(new ResourceAttribute<Entity, Request, Detail, Summary>(), []);
        services.AddSchemataResources(schemata);
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static async Task<CreateResultBase<Detail>> DispatchCreateAsync(ServiceProvider services, Request request) {
        using var scope = services.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        return await dispatcher.SendAsync<CreateResourceRequest<Entity, Request, Detail>, CreateResultBase<Detail>>(
            new(request, null), CancellationToken.None);
    }

    private static async Task<UpdateResultBase<Detail>> DispatchUpdateAsync(ServiceProvider services, string name, Request request) {
        using var scope = services.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        return await dispatcher.SendAsync<UpdateResourceRequest<Entity, Request, Detail>, UpdateResultBase<Detail>>(
            new(name, request, null), CancellationToken.None);
    }

    #endregion

    #region Fixtures

    [CanonicalName("tenants/{tenant}/hosts/{host}")]
    public sealed class Entity : ICanonicalName
    {
        public string? Tenant        { get; set; }
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    public sealed class Request : ICanonicalName, IRequestIdentification
    {
        public string? DisplayName { get; set; }
        public string? RequestId   { get; set; }

        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    public sealed class Detail : ICanonicalName, IChild, IFreshness, IConcurrency
    {
        public string? Parent { get; set; }

        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }

        public string? EntityTag { get; set; }

        public Guid Timestamp { get; set; }
    }

    public sealed class Summary : ICanonicalName
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    public sealed record ForwardInnerRequest : IRequest<Detail>;

    #endregion
}
