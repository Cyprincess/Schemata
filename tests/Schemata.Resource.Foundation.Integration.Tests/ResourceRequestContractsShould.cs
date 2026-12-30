using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Dispatch;
using Schemata.Dispatch.RabbitMq;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Resource.Foundation;
using Schemata.Resource.Skeleton;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Advisors;
using Schemata.Tests.Shared;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Tests.Shared.DomainRequestFixture;
using PrimaryKeyAttribute = Schemata.Abstractions.Entities.PrimaryKeyAttribute;
using ValidationException = Schemata.Abstractions.Exceptions.ValidationException;

namespace Schemata.Resource.Foundation.Integration.Tests;

public sealed class ResourceRequestContractsShould
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Resource_Isolates_Closures_Verbs_Operations_Identity_And_Supports_Handler_Replacement(
        bool clientTransportFirst, bool workerTransportFirst
    ) {
        using var broker = new BrokerPair(serviceName: "res-domain", autoForward: true);
        var setupToken   = CancellationToken.None;
        var hits         = new List<string>();
        var targets      = new List<ResourceTarget>();
        var useCustomGet = false;

        using var workerDb = new SqliteConnection("Data Source=:memory:");
        using var clientDb = new SqliteConnection("Data Source=:memory:");
        await workerDb.OpenAsync(setupToken);
        await clientDb.OpenAsync(setupToken);

        void RegisterResources(IServiceCollection services, bool isWorker) {
            services.AddLogging();
            services.AddDbContextFactory<ResourceDomainDbContext>(o => o
                .UseSqlite(isWorker ? workerDb : clientDb)
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            services.AddRepository<WidgetEntity, EfCoreRepository<ResourceDomainDbContext, WidgetEntity>>();
            services.AddRepository<GadgetEntity, EfCoreRepository<ResourceDomainDbContext, GadgetEntity>>();
            services.AddScoped<IUnitOfWork<ResourceDomainDbContext>, EfCoreUnitOfWork<ResourceDomainDbContext>>();
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<WidgetEntity>, AutoNameAdvisor<WidgetEntity>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<WidgetEntity>, AdviceAddCanonicalName<WidgetEntity>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<GadgetEntity>, AutoNameAdvisor<GadgetEntity>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<GadgetEntity>, AdviceAddCanonicalName<GadgetEntity>>());

            var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
            builder.UseMapster();
            builder.UseSecurity(options => options.PermissionClaimType = ClaimTypes.Role);
            var schemata = new SchemataOptions();
            var registry = ResourceRegistry.GetOrAdd(schemata, services);
            registry.ActivateAuthorization(typeof(WidgetEntity));
            var approve = new ResourceMethodAttribute("approve", typeof(ApproveWidgetHandler));
            var reject = new ResourceMethodAttribute("reject", typeof(RejectWidgetHandler), ResourceMethodScope.Collection);
            var archive = new ResourceMethodAttribute("archive", typeof(ArchiveWidgetHandler));
            registry.Add(
                new ResourceAttribute(typeof(WidgetEntity), typeof(WidgetEntity), typeof(WidgetEntity), typeof(WidgetEntity)) {
                    Operations = [Operations.Get, Operations.List, Operations.Create, Operations.Update],
                },
                (isWorker == clientTransportFirst) ? [approve, reject, archive] : [reject, approve, archive]);
            registry.Add(
                new ResourceAttribute(typeof(GadgetEntity), typeof(GadgetEntity), typeof(GadgetEntity), typeof(GadgetEntity)) {
                    Operations = [Operations.Get, Operations.Create],
                },
                [
                    new ResourceMethodAttribute("approve", typeof(ApproveGadgetHandler)),
                ]);
            builder.Invoke(services);
            services.AddSchemataResources(schemata);

            if (isWorker) {
                services.AddSingleton(hits);
                services.AddKeyedSingleton<IResourceTargetPolicy>(typeof(WidgetEntity), new ReviewTargetPolicy(targets));
            }
        }

        var clientServices = new ServiceCollection();
        Configure(broker, clientServices, false, clientTransportFirst, services => RegisterResources(services, false));
        var workerServices = new ServiceCollection();
        Configure(broker, workerServices, true, workerTransportFirst, services => RegisterResources(services, true));
        workerServices.Replace(ServiceDescriptor.Scoped<IRequestHandler<GetResourceQueryRequest<WidgetEntity, WidgetEntity>, GetResultBase<WidgetEntity>>>(sp =>
            useCustomGet
                ? new CustomGetWidgetHandler()
                : sp.GetRequiredKeyedService<IRequestHandler<GetResourceQueryRequest<WidgetEntity, WidgetEntity>, GetResultBase<WidgetEntity>>>(ResourceConstants.Handlers.Default)));

        await using var clientRoot = clientServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var workerRoot = workerServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using (var init = workerRoot.CreateAsyncScope()) {
            await init.ServiceProvider.GetRequiredService<ResourceDomainDbContext>().Database.EnsureCreatedAsync(setupToken);
        }

        await broker.RunDomainWorkerAsync(workerRoot, setupToken, async ct => {
            // Disabled operation (Delete on WidgetEntity) is NOT bound on consumer and sender fails before touching broker.
            Assert.DoesNotContain("resource.v1.widgets.delete", broker.Bindings);
            Assert.Contains("resource.v1.widgets.get", broker.Bindings);
            Assert.Contains("resource.v1.widgets.method.approve+reject", broker.Bindings);
            Assert.Contains("resource.v1.widgets.method.archive", broker.Bindings);
            Assert.Contains("resource.v1.gadgets.method.approve", broker.Bindings);

            await using var scope = clientRoot.CreateAsyncScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

            var reqsBeforeDisabled = broker.Requests.Count;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                dispatcher.SendAsync<DeleteResourceRequest<WidgetEntity, WidgetEntity>, DeleteResultBase<WidgetEntity>>(
                    new("widgets/w1", null, null), ct));
            Assert.Equal(reqsBeforeDisabled, broker.Requests.Count);

            // Seed one widget and one gadget via remote Create.
            var alice = Caller("alice", "widget-entity.create", "widget-entity.get", "widget-entity.approve", "widget-entity.archive");
            var createdWidget = await dispatcher.SendAsync<CreateResourceRequest<WidgetEntity, WidgetEntity, WidgetEntity>, CreateResultBase<WidgetEntity>>(
                new(new WidgetEntity { Label = "original" }, alice), ct);
            var widgetName = createdWidget.Detail?.CanonicalName;
            Assert.NotNull(widgetName);
            Assert.StartsWith("widgets/", widgetName!, StringComparison.Ordinal);

            var createdGadget = await dispatcher.SendAsync<CreateResourceRequest<GadgetEntity, GadgetEntity, GadgetEntity>, CreateResultBase<GadgetEntity>>(
                new(new GadgetEntity { Label = "gear" }, alice), ct);
            var gadgetName = createdGadget.Detail?.CanonicalName;
            Assert.NotNull(gadgetName);
            Assert.StartsWith("gadgets/", gadgetName!, StringComparison.Ordinal);

            // Two verbs on same closure (approve/reject), different custom method on same entity (archive),
            // and different entity sharing ReviewDto (GadgetEntity approve) do NOT cross routes.
            var rApprove = await dispatcher.SendAsync<ResourceMethodRequest<WidgetEntity, SharedReviewRequest, SharedReviewResponse>, SharedReviewResponse>(
                new("approve", widgetName, new() { Note = "ok" }, alice), ct);
            var beforeReject = broker.Requests.Count;
            await Assert.ThrowsAsync<PermissionDeniedException>(() =>
                dispatcher.SendAsync<ResourceMethodRequest<WidgetEntity, SharedReviewRequest, SharedReviewResponse>, SharedReviewResponse>(
                    new("reject", widgetName, new() { Note = "no" }, alice), ct));
            Assert.Equal(beforeReject + 1, broker.Requests.Count);
            Assert.DoesNotContain("widget:reject", hits);
            var bob = Caller("bob", "widget-entity.reject");
            var rReject = await dispatcher.SendAsync<ResourceMethodRequest<WidgetEntity, SharedReviewRequest, SharedReviewResponse>, SharedReviewResponse>(
                new("reject", widgetName, new() { Note = "no" }, bob), ct);
            Assert.Equal(beforeReject + 2, broker.Requests.Count);
            Assert.Equal(ResourceTarget.Collection("reject", typeof(WidgetEntity)), targets[^1]);
            var rArchive = await dispatcher.SendAsync<ResourceMethodRequest<WidgetEntity, ArchiveWidgetRequest, SharedReviewResponse>, SharedReviewResponse>(
                new("archive", widgetName, new() { Reason = "old" }, alice), ct);
            var rGadget = await dispatcher.SendAsync<ResourceMethodRequest<GadgetEntity, SharedReviewRequest, SharedReviewResponse>, SharedReviewResponse>(
                new("approve", gadgetName, new() { Note = "g-ok" }, alice), ct);

            Assert.Equal("widget:approve:alice:ok", rApprove.Result);
            Assert.Equal("widget:reject:bob:no", rReject.Result);
            Assert.Equal("widget:archive:alice:old", rArchive.Result);
            Assert.Equal("gadget:approve:alice:g-ok", rGadget.Result);

            // Mismatched verb on closure is rejected BEFORE business execution.
            var hitsBeforeMismatch = hits.Count;
            var requestsBeforeMismatch = broker.Requests.Count;
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                dispatcher.SendAsync<ResourceMethodRequest<WidgetEntity, SharedReviewRequest, SharedReviewResponse>, SharedReviewResponse>(
                    new("archive", widgetName, new() { Note = "forged" }, alice), ct));
            Assert.Equal(hitsBeforeMismatch, hits.Count);
            Assert.Equal(requestsBeforeMismatch, broker.Requests.Count);

            // Body-supplied identity is ignored; outer & inner Principal both get verified caller (including null); Dispatch is null.
            await using var workerScope = workerRoot.CreateAsyncScope();
            var contracts = workerRoot.GetRequiredService<RequestContracts>();
            var contract  = contracts.Require(typeof(ResourceMethodRequest<WidgetEntity, SharedReviewRequest, SharedReviewResponse>), typeof(SharedReviewResponse));
            var forgedBody = JsonDocument.Parse(
                """{"verb":"approve","name":"widgets/w1","principal":{"name":"evil"},"dispatch":{"reached":true},"request":{"note":"hi","principal":{"name":"evil"}}}""")
                .RootElement.Clone();

            var outgoing = new ResourceMethodRequest<WidgetEntity, SharedReviewRequest, SharedReviewResponse>(
                "approve", widgetName, new() { Note = null }, alice);
            var body = contract.EncodeRequest(outgoing, scope.ServiceProvider);
            Assert.Equal(JsonValueKind.Null, body.GetProperty("request").GetProperty("note").ValueKind);
            var received = Assert.IsType<ResourceMethodRequest<WidgetEntity, SharedReviewRequest, SharedReviewResponse>>(
                contract.DecodeRequest(body, alice, workerScope.ServiceProvider));
            Assert.Null(received.Request.Note);
            var nullResult = await dispatcher.SendAsync<ResourceMethodRequest<WidgetEntity, SharedReviewRequest, SharedReviewResponse>, SharedReviewResponse>(outgoing, ct);
            Assert.Null(nullResult.Result);

            var decodedAuth = Assert.IsType<ResourceMethodRequest<WidgetEntity, SharedReviewRequest, SharedReviewResponse>>(
                contract.DecodeRequest(forgedBody, alice, workerScope.ServiceProvider));
            Assert.Same(alice, decodedAuth.Principal);
            Assert.Same(alice, decodedAuth.Request.Principal);
            Assert.Null(decodedAuth.Dispatch);

            var decodedNull = Assert.IsType<ResourceMethodRequest<WidgetEntity, SharedReviewRequest, SharedReviewResponse>>(
                contract.DecodeRequest(forgedBody, null, workerScope.ServiceProvider));
            Assert.Null(decodedNull.Principal);
            Assert.Null(decodedNull.Request.Principal);
            Assert.Null(decodedNull.Dispatch);

            // Mismatched verb decoded directly on worker throws InvalidDataException before business execution.
            var badVerbBody = JsonDocument.Parse("""{"verb":"bogus","name":"widgets/w1","request":{"note":"x"}}""").RootElement.Clone();
            Assert.Throws<InvalidDataException>(() => contract.DecodeRequest(badVerbBody, alice, workerScope.ServiceProvider));

            // Same contract works with default handler AND application replacement handler without new registration.
            useCustomGet = false;
            var defaultGot = await dispatcher.SendAsync<GetResourceQueryRequest<WidgetEntity, WidgetEntity>, GetResultBase<WidgetEntity>>(
                new(new GetRequest { CanonicalName = widgetName }, alice), ct);
            Assert.Equal("original", defaultGot.Detail?.Label);

            useCustomGet = true;
            var customGot = await dispatcher.SendAsync<GetResourceQueryRequest<WidgetEntity, WidgetEntity>, GetResultBase<WidgetEntity>>(
                new(new GetRequest { CanonicalName = widgetName }, alice), ct);
            Assert.Equal("replaced-handler", customGot.Detail?.Label);
        });
    }

    [Table("DomainWidgets")]
    [CanonicalName("widgets/{widget}")]
    [PrimaryKey(nameof(Uid))]
    public sealed class WidgetEntity : IIdentifier, ICanonicalName, IConcurrency, ITimestamp
    {
        public Guid      Uid           { get; set; }
        public string?   Name          { get; set; }
        public string?   CanonicalName { get; set; }
        public string?   Label         { get; set; }
        public Guid      Timestamp     { get; set; }
        public DateTime? CreateTime    { get; set; }
        public DateTime? UpdateTime    { get; set; }
    }

    [Table("DomainGadgets")]
    [CanonicalName("gadgets/{gadget}")]
    [PrimaryKey(nameof(Uid))]
    public sealed class GadgetEntity : IIdentifier, ICanonicalName, IConcurrency, ITimestamp
    {
        public Guid      Uid           { get; set; }
        public string?   Name          { get; set; }
        public string?   CanonicalName { get; set; }
        public string?   Label         { get; set; }
        public Guid      Timestamp     { get; set; }
        public DateTime? CreateTime    { get; set; }
        public DateTime? UpdateTime    { get; set; }
    }

    public sealed class SharedReviewRequest : ICommand<SharedReviewResponse>, ICanonicalName, IRequestPrincipal
    {
        public string?          Note          { get; set; } = "initializer";
        public string?          Name          { get; set; }
        public string?          CanonicalName { get; set; }
        public ClaimsPrincipal? Principal     { get; set; }
    }

    public sealed class ArchiveWidgetRequest : ICommand<SharedReviewResponse>, ICanonicalName, IRequestPrincipal
    {
        public string?          Reason        { get; set; }
        public string?          Name          { get; set; }
        public string?          CanonicalName { get; set; }
        public ClaimsPrincipal? Principal     { get; set; }
    }

    public sealed class SharedReviewResponse : ICanonicalName
    {
        public string? Result        { get; set; } = "initializer";
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    private sealed class ReviewTargetPolicy(List<ResourceTarget> targets) : IResourceTargetPolicy
    {
        public Task<AccessDecision> EvaluateAsync(ResourceTarget target, ClaimsPrincipal? principal, CancellationToken ct = default) {
            targets.Add(target);
            return Task.FromResult(target.Operation == "reject" && principal?.Identity?.Name != "bob"
                ? AccessDecision.Denied : AccessDecision.Allowed);
        }
    }

    private sealed class ApproveWidgetHandler(List<string> hits) : IRequestHandler<SharedReviewRequest, SharedReviewResponse>
    {
        public Task<SharedReviewResponse> HandleAsync(SharedReviewRequest req, AdviceContext ctx, CancellationToken ct = default) {
            hits.Add("widget:approve");
            return Task.FromResult(new SharedReviewResponse {
                Result = req.Note is null ? null : $"widget:approve:{req.Principal?.Identity?.Name}:{req.Note}",
            });
        }
    }

    private sealed class RejectWidgetHandler(List<string> hits) : IRequestHandler<SharedReviewRequest, SharedReviewResponse>
    {
        public Task<SharedReviewResponse> HandleAsync(SharedReviewRequest req, AdviceContext ctx, CancellationToken ct = default) {
            hits.Add("widget:reject");
            return Task.FromResult(new SharedReviewResponse { Result = $"widget:reject:{req.Principal?.Identity?.Name}:{req.Note}" });
        }
    }

    private sealed class ArchiveWidgetHandler(List<string> hits) : IRequestHandler<ArchiveWidgetRequest, SharedReviewResponse>
    {
        public Task<SharedReviewResponse> HandleAsync(ArchiveWidgetRequest req, AdviceContext ctx, CancellationToken ct = default) {
            hits.Add("widget:archive");
            return Task.FromResult(new SharedReviewResponse { Result = $"widget:archive:{req.Principal?.Identity?.Name}:{req.Reason}" });
        }
    }

    private sealed class ApproveGadgetHandler(List<string> hits) : IRequestHandler<SharedReviewRequest, SharedReviewResponse>
    {
        public Task<SharedReviewResponse> HandleAsync(SharedReviewRequest req, AdviceContext ctx, CancellationToken ct = default) {
            hits.Add("gadget:approve");
            return Task.FromResult(new SharedReviewResponse { Result = $"gadget:approve:{req.Principal?.Identity?.Name}:{req.Note}" });
        }
    }

    private sealed class CustomGetWidgetHandler : IRequestHandler<GetResourceQueryRequest<WidgetEntity, WidgetEntity>, GetResultBase<WidgetEntity>>
    {
        public Task<GetResultBase<WidgetEntity>> HandleAsync(GetResourceQueryRequest<WidgetEntity, WidgetEntity> req, AdviceContext ctx, CancellationToken ct = default) =>
            Task.FromResult(new GetResultBase<WidgetEntity> {
                Detail = new WidgetEntity { CanonicalName = req.Request.CanonicalName, Label = "replaced-handler" },
            });
    }

    private sealed class ResourceDomainDbContext(DbContextOptions<ResourceDomainDbContext> options) : DbContext(options)
    {
        public DbSet<WidgetEntity> Widgets => Set<WidgetEntity>();
        public DbSet<GadgetEntity> Gadgets => Set<GadgetEntity>();
    }
}
