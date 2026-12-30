using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Caching.Skeleton;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Entity.Repository;
using Schemata.Mapping.Skeleton;
using Schemata.Dispatch;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Tests.Shared.Resources;
using Xunit;

namespace Schemata.Resource.Foundation.Integration.Tests;

public class ResourceInstallationReplayShould
{
    private const string Name = "replayWidgets/one";
    private const string StaleTag = "W/\"stale\"";

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task WithoutFreshness_PublicHostReplay_AllowsStaleUpdateAndDeleteWithoutResponseTag(bool withoutFirst, bool repeatInstall) {
        await using var app = BuildHost(withoutFirst, repeatInstall);
        using var scope = app.Services.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        var result = await dispatcher.SendAsync<UpdateResourceRequest<Widget, Widget, Widget>, UpdateResultBase<Widget>>(
            new(Name, new() { EntityTag = StaleTag }, null));
        Assert.NotNull(result.Detail);
        Assert.Null(result.Detail.EntityTag);

        await dispatcher.SendAsync<DeleteResourceRequest<Widget, Widget>, DeleteResultBase<Widget>>(
            new(Name, StaleTag, null));
        var mutation = Mock.Get(scope.ServiceProvider.GetRequiredService<IResourceMutation<Widget>>());
        mutation.Verify(m => m.UpdateAsync(It.IsAny<Widget>(), It.Is<IUnitOfWork?>(unit => unit != null), Operations.Update, It.IsAny<CancellationToken>()), Times.Once);
        mutation.Verify(m => m.DeleteAsync(It.IsAny<Widget>(), It.Is<IUnitOfWork?>(unit => unit != null), Operations.Delete, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutFreshness_CustomMethodRegistrationOrder_AllowsStaleTag(bool withoutFirst) {
        await using var app = BuildHost(withoutFirst);
        using var scope = app.Services.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        var result = await dispatcher.SendAsync<ResourceMethodRequest<Widget, InspectRequest, Widget>, Widget>(
            new("inspect", Name, new() { EntityTag = StaleTag }, null));

        Assert.Equal(Name, result.CanonicalName);
        Assert.Null(result.EntityTag);
    }

    [Fact]
    public async Task WithoutMethodIdempotency_IdentifiedDispatch_BypassesTheCache() {
        var cache = new Mock<ICacheProvider>();
        cache.Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync((byte[]?)null);
        await using var app = BuildHost(cache: cache, methodIdempotency: false);
        using var scope = app.Services.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        var response = await dispatcher.SendAsync<ResourceMethodRequest<Widget, IdentifiedRequest, Widget>, Widget>(
            new("identify", Name, new() { CanonicalName = Name, RequestId = "req-1" }, null));

        Assert.NotNull(response);
        cache.Verify(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        cache.Verify(c => c.TryAddAsync(
            It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task RegisteredMethodIdempotency_NormalReturn_FinalizesAndReplaysResponse() {
        var store = new Dictionary<string, byte[]>();
        var cache = new Mock<ICacheProvider>();
        cache.Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync((string key, CancellationToken _) => store.TryGetValue(key, out var value) ? value : null);
        cache.Setup(c => c.TryAddAsync(
                  It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync((string key, byte[] value, CacheEntryOptions _, CancellationToken _) => store.TryAdd(key, value));
        cache.Setup(c => c.TryReplaceAsync(
                  It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
                  It.IsAny<CancellationToken>()))
             .ReturnsAsync((string key, byte[] expected, byte[] replacement, CacheEntryOptions _, CancellationToken _) => {
                  if (!store.TryGetValue(key, out var current) || !current.SequenceEqual(expected)) {
                      return false;
                  }

                  store[key] = replacement;
                  return true;
              });
        await using var app = BuildHost(cache: cache, methodIdempotency: true);
        using var scope = app.Services.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        var first = await dispatcher.SendAsync<ResourceMethodRequest<Widget, IdentifiedRequest, Widget>, Widget>(
            new("identify", Name, new() { CanonicalName = Name, RequestId = "req-1" }, null));
        var replay = await dispatcher.SendAsync<ResourceMethodRequest<Widget, IdentifiedRequest, Widget>, Widget>(
            new("identify", Name, new() { CanonicalName = Name, RequestId = "req-1" }, null));

        Assert.Equal(first.CanonicalName, replay.CanonicalName);
        cache.Verify(c => c.TryAddAsync(
            It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
        cache.Verify(c => c.TryReplaceAsync(
            It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
            It.IsAny<CancellationToken>()),
            Times.Once);
        cache.Verify(c => c.TryRemoveAsync(
            It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()),
            Times.Never);
        var repository = Mock.Get(scope.ServiceProvider.GetRequiredService<IRepository<Widget>>());
        repository.Verify(r => r.SingleOrDefaultAsync(
            It.IsAny<Func<IQueryable<Widget>, IQueryable<Widget>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task FreshnessInstalled_PublicHostReplay_RejectsStaleCustomMethod() {
        await using var app = BuildHost(disableFreshness: false);
        using var scope = app.Services.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        await Assert.ThrowsAsync<AbortedException>(() => dispatcher.SendAsync<ResourceMethodRequest<Widget, InspectRequest, Widget>, Widget>(
            new("inspect", Name, new() { EntityTag = StaleTag }, null)));
    }

    [Fact]
    public async Task FreshnessInstalled_PublicHostReplay_EmitsTagAndRejectsStaleStandardWrites() {
        await using var app = BuildHost(disableFreshness: false);
        using var scope = app.Services.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var result = await dispatcher.SendAsync<GetResourceQueryRequest<Widget, Widget>, GetResultBase<Widget>>(
            new(new() { CanonicalName = Name }, null));
        Assert.NotNull(result.Detail);
        Assert.Equal("W/\"suMxj6KJyUSSJw7pws0CTw\"", result.Detail.EntityTag);

        await Assert.ThrowsAsync<AbortedException>(() => dispatcher.SendAsync<UpdateResourceRequest<Widget, Widget, Widget>, UpdateResultBase<Widget>>(
            new(Name, new() { EntityTag = StaleTag }, null)));
        await Assert.ThrowsAsync<AbortedException>(() => dispatcher.SendAsync<DeleteResourceRequest<Widget, Widget>, DeleteResultBase<Widget>>(
            new(Name, StaleTag, null)));
        var mutation = Mock.Get(scope.ServiceProvider.GetRequiredService<IResourceMutation<Widget>>());
        mutation.Verify(m => m.UpdateAsync(It.IsAny<Widget>(), It.IsAny<IUnitOfWork?>(), Operations.Update, It.IsAny<CancellationToken>()), Times.Never);
        mutation.Verify(m => m.DeleteAsync(It.IsAny<Widget>(), null, Operations.Delete, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Custom_Tag_From_Get_Governs_Update_Delete_And_Method_Without_Timestamp() {
        await using var app = BuildHost(disableFreshness: false, customProvider: true);
        using var scope = app.Services.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var read = await dispatcher.SendAsync<GetResourceQueryRequest<Widget, Widget>, GetResultBase<Widget>>(
            new(new() { CanonicalName = Name }, null));
        var tag = Assert.IsType<Widget>(read.Detail).EntityTag;
        Assert.Equal("W/\"domain\"", tag);

        Task<UpdateResultBase<Widget>> Update(string? value) => dispatcher.SendAsync<UpdateResourceRequest<Widget, Widget, Widget>, UpdateResultBase<Widget>>(
            new(Name, new() { EntityTag = value }, null));
        Task<DeleteResultBase<Widget>> Delete(string? value) => dispatcher.SendAsync<DeleteResourceRequest<Widget, Widget>, DeleteResultBase<Widget>>(
            new(Name, value, null));
        Task<Widget> Inspect(string? value) => dispatcher.SendAsync<ResourceMethodRequest<Widget, InspectRequest, Widget>, Widget>(
            new("inspect", Name, new() { EntityTag = value }, null));

        await Assert.ThrowsAsync<AbortedException>(() => Update(StaleTag));
        await Assert.ThrowsAsync<AbortedException>(() => Delete(StaleTag));
        await Assert.ThrowsAsync<AbortedException>(() => Inspect(StaleTag));

        Assert.Equal(Name, (await Update(tag)).Detail?.CanonicalName);
        Assert.Equal(Name, (await Inspect(tag)).CanonicalName);
        await Delete(tag);
    }

    [Fact]
    public async Task WithoutFreshness_PublicHostReplay_PreservesCustomEntityTagProvider() {
        await using var app = BuildHost(customProvider: true);
        using var scope = app.Services.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        var result = await dispatcher.SendAsync<GetResourceQueryRequest<Widget, Widget>, GetResultBase<Widget>>(
            new(new() { CanonicalName = Name }, null));

        Assert.NotNull(result.Detail);
        Assert.Equal("W/\"domain\"", result.Detail.EntityTag);
    }

    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("freshness")]
    [InlineData("all")]
    public async Task DeferredExclusion_WithoutResources_PublicHostBootsWithEmptyRegistry(string exclusion) {
        var builder = WebApplication.CreateBuilder();
        builder.UseSchemata(schema => {
            var deferred = new SchemataResourceBuilder(schema.Options, schema.Services);
            if (exclusion is "create" or "all") deferred.WithoutCreateValidation();
            if (exclusion is "update" or "all") deferred.WithoutUpdateValidation();
            if (exclusion is "freshness" or "all") deferred.WithoutFreshness();
            schema.UseResource();
        });
        await using var empty = builder.Build();
        Assert.Empty(empty.Services.GetRequiredService<ResourceRegistry>().Resources);
    }

    [Fact]
    public async Task DeferredExclusions_PublicHostDispatchesLaterResourceWithoutFreshness() {
        await using var populated = BuildHost(deferred: true);
        using var scope = populated.Services.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var result = await dispatcher.SendAsync<ResourceMethodRequest<Widget, InspectRequest, Widget>, Widget>(
            new("inspect", Name, new() { EntityTag = StaleTag }, null));
        Assert.Equal(Name, result.CanonicalName);
        Assert.Null(result.EntityTag);
    }

    [Fact]
    public async Task DefaultOrder_UserFeature_DeclaresResourceBeforeSinglePassEmission() {
        var entity     = new Widget { Name = "one", CanonicalName = Name, Timestamp = Guid.Parse("00000000-0000-0000-0000-000000000001") };
        var repository = new Mock<IRepository<Widget>>();
        repository.Setup(r => r.SingleOrDefaultAsync(
                              It.IsAny<Func<IQueryable<Widget>, IQueryable<Widget>>>(),
                              It.IsAny<CancellationToken>(),
                              It.IsAny<QueryOptions>()))
                  .Returns(new ValueTask<Widget?>(entity));

        var builder = WebApplication.CreateBuilder();
        builder.UseSchemata(schema => {
            schema.UseResource();
            schema.AddFeature<DefaultOrderUserFeature>();
            schema.Services.AddSingleton(repository.Object);
            schema.Services.AddSingleton(Mock.Of<ICacheProvider>());
            schema.Services.AddSingleton(ResourceMutationMock.Create<Widget>().Object);
        });

        await using var app   = builder.Build();
        using var       scope = app.Services.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var result = await dispatcher.SendAsync<ResourceMethodRequest<Widget, InspectRequest, Widget>, Widget>(
            new("inspect", Name, new(), null));

        Assert.Equal(Name, result.CanonicalName);
    }

    private sealed class DefaultOrderUserFeature : Schemata.Core.Features.FeatureBase
    {
        public override void ConfigureServices(
            IServiceCollection                               services,
            SchemataOptions                                  schemata,
            Configurators                                    configurators,
            Microsoft.Extensions.Configuration.IConfiguration configuration,
            Microsoft.AspNetCore.Hosting.IWebHostEnvironment  environment
        ) {
            new SchemataResourceBuilder(schemata, services)
                .Use<Widget, Widget, Widget, Widget>(null, descriptor => descriptor.Methods = [new("inspect", typeof(InspectHandler))]);
        }
    }

    private static WebApplication BuildHost(bool withoutFirst = true, bool repeatInstall = false, bool disableFreshness = true, bool customProvider = false, bool deferred = false, Mock<ICacheProvider>? cache = null, bool methodIdempotency = true) {
        var builder = WebApplication.CreateBuilder();
        SchemataBuilder? configured = null;
        var entity = new Widget {
            Name = "one", CanonicalName = Name,
            Timestamp = customProvider ? Guid.Empty : Guid.Parse("8f31e3b2-89a2-44c9-9227-0ee9c2cd024f"),
        };
        var repository = new Mock<IRepository<Widget>>();
        repository.Setup(r => r.Begin()).Returns(() => UnitOfWorkMock.Create().Object);
        repository.Setup(r => r.SingleOrDefaultAsync(It.IsAny<Func<IQueryable<Widget>, IQueryable<Widget>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .Returns(new ValueTask<Widget?>(entity));
        var mapper = new Mock<ISimpleMapper>();
        mapper.Setup(m => m.Map<Widget, Widget>(It.IsAny<Widget>())).Returns(() => new Widget {
            Name = entity.Name, CanonicalName = entity.CanonicalName, Timestamp = entity.Timestamp,
        });
        builder.UseSchemata(schema => {
            configured = schema;
            if (deferred) {
                new SchemataResourceBuilder(schema.Options, schema.Services)
                    .WithoutCreateValidation().WithoutUpdateValidation().WithoutFreshness();
            }
            var resource = schema.UseResource();
            if (disableFreshness && withoutFirst) resource.WithoutFreshness();
            if (!methodIdempotency) resource.WithoutMethodIdempotency();
            resource.Use<Widget, Widget, Widget, Widget>(null, descriptor => descriptor.Methods = [
                new("inspect", typeof(InspectHandler)),
                new("identify", typeof(IdentifiedHandler)),
            ]);
            if (disableFreshness && !withoutFirst) resource.WithoutFreshness();
            if (repeatInstall) schema.UseResource();
            schema.Services.AddSingleton(repository.Object);
            schema.Services.AddSingleton(mapper.Object);
            schema.Services.AddSingleton(cache?.Object ?? Mock.Of<ICacheProvider>());
            schema.Services.AddSingleton(ResourceMutationMock.Create<Widget>().Object);
            if (customProvider) {
                schema.Services.AddSingleton<IEntityTagProvider, DomainEntityTags>();
                schema.Services.AddKeyedSingleton<IEntityTagProvider, DomainEntityTags>("domain");
            }
        });
        if (repeatInstall) configured!.Invoke(builder.Services);
        return builder.Build();
    }

    [CanonicalName("replayWidgets/{widget}")]
    public sealed class Widget : ICanonicalName, IConcurrency, IFreshness
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
        public Guid Timestamp { get; set; }
        public string? EntityTag { get; set; }
    }

    public sealed class InspectRequest : ICanonicalName, IFreshness, ICommand<Widget>, IRequestPrincipal
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
        public string? EntityTag { get; set; }
        public ClaimsPrincipal? Principal { get; set; }
    }

    public sealed class InspectHandler(IRepository<Widget> repository) : IRequestHandler<InspectRequest, Widget>
    {
        public async Task<Widget> HandleAsync(InspectRequest request, AdviceContext context, CancellationToken ct = default) {
            return (await repository.SingleOrDefaultAsync(q => q.Where(w => w.CanonicalName == request.CanonicalName), ct))!;
        }
    }

    public sealed class IdentifiedRequest : ICanonicalName, ICommand<Widget>, IRequestPrincipal, IRequestIdentification
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
        public string? RequestId     { get; set; }
        public ClaimsPrincipal? Principal { get; set; }
    }

    public sealed class IdentifiedHandler(IRepository<Widget> repository) : IRequestHandler<IdentifiedRequest, Widget>
    {
        public async Task<Widget> HandleAsync(IdentifiedRequest request, AdviceContext context, CancellationToken ct = default) {
            var widget = (await repository.SingleOrDefaultAsync(q => q.Where(w => w.CanonicalName == request.CanonicalName), ct))!;
            return widget;
        }
    }

    public sealed class DomainEntityTags : IEntityTagProvider
    {
        public string? GetEntityTag<TEntity, TDetail>(TDetail? detail, AdviceContext ctx)
            where TEntity : class, ICanonicalName
            where TDetail : class, ICanonicalName => "W/\"domain\"";
    }
}
