using Schemata.Core.Building;
using System;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.AspNetCore.Builder;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Core;
using Schemata.Common;
using Schemata.Dispatch;
using Schemata.Resource.Foundation;
using Schemata.Resource.Foundation.Handlers;
using Xunit;
using Moq;
using Schemata.Entity.Repository;
using Schemata.Mapping.Skeleton;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Caching.Skeleton;
using Schemata.Dispatch.Advisors;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Tests.Shared.Resources;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;

using Schemata.Abstractions.Advisors;
namespace Schemata.Resource.Foundation.Integration.Tests;

public class SchemataResourceFeatureRegisterMethodShould
{
    [Fact]
    public async Task Plain_Resource_Exposes_No_Custom_Methods() {
        var services = new ServiceCollection();
        var options = new SchemataOptions();
        new SchemataResourceBuilder(options, services).Use<PlainEntity, PlainEntity, PlainEntity, PlainEntity>();
        services.AddSchemataResources(options);
        AddRunDependencies(services);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<ResourceRegistry>();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        Assert.Empty(registry.GetMethods(typeof(PlainEntity)));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.SendAsync<
            ResourceMethodRequest<PlainEntity, PlainRunRequest, RunResponse>, RunResponse>(
                new("run", "accounts/one/results/one", new(), null)));
        Assert.Contains(typeof(ResourceMethodRequest<PlainEntity, PlainRunRequest, RunResponse>).FullName!, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StoreBuiltInMethods_WhenResourceIsSoftDeletable() {
        var services = new ServiceCollection();
        var options = new SchemataOptions();
        services.AddSchemataResources(options);
        var registry = new ResourceRegistry();
        var resource = new ResourceAttribute<SoftEntity>();

        services.AddResource(resource, registry);

        var methods = registry.GetMethods(typeof(SoftEntity)).OrderBy(m => m.Verb).ToArray();

        Assert.Equal(3, methods.Length);
        Assert.Equal("expunge", methods[0].Verb);
        Assert.Equal(typeof(ExpungeHandler<SoftEntity>), methods[0].Handler);
        Assert.Equal(ResourceMethodScope.Instance, methods[0].Scope);
        Assert.Equal("purge", methods[1].Verb);
        Assert.Equal(typeof(PurgeHandler<SoftEntity>), methods[1].Handler);
        Assert.Equal(ResourceMethodScope.Collection, methods[1].Scope);
        Assert.Equal("undelete", methods[2].Verb);
        Assert.Equal(ResourceMethodScope.Instance, methods[2].Scope);
        const string name = "accounts/one/softResults/archived";
        var row = new SoftEntity {
            Name = "archived", Account = "one", CanonicalName = name,
            DeleteTime = new DateTime(2026, 1, 1), PurgeTime = new DateTime(2026, 1, 8),
        };
        var unit = UnitOfWorkMock.Create();
        var repository = UnitOfWorkMock.Repository<SoftEntity>(unit);
        repository.Setup(r => r.SingleOrDefaultAsync(It.IsAny<Func<IQueryable<SoftEntity>, IQueryable<SoftEntity>>>(),
            It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .Returns((Func<IQueryable<SoftEntity>, IQueryable<SoftEntity>> query, CancellationToken _, QueryOptions _) =>
                new ValueTask<SoftEntity?>(query(new[] { row }.AsQueryable()).SingleOrDefault()));
        var mapper = new Mock<ISimpleMapper>(MockBehavior.Strict);
        mapper.Setup(m => m.Map<SoftEntity, SoftEntity>(row)).Returns(row);
        services.AddSingleton(repository.Object);
        services.AddSingleton(mapper.Object);
        var owner = ResourceMutationMock.Create<SoftEntity>();
        services.AddSingleton(owner.Object);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredKeyedService<
            IRequestHandler<UndeleteResourceRequest<SoftEntity, SoftEntity>, SoftEntity?>>((typeof(SoftEntity), "undelete"));
        var restored = await handler.HandleAsync(new() { CanonicalName = name }, new(scope.ServiceProvider));

        Assert.Equal(name, restored?.CanonicalName);
        Assert.Null(row.DeleteTime);
        Assert.Null(row.PurgeTime);
        owner.Verify(o => o.UpdateAsync(row, unit.Object, Operations.Undelete, CancellationToken.None), Times.Once);
        unit.Verify(u => u.CommitAsync(CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task PreserveUserDeclaredVerb_WhenSoftDeletableResourceOverridesBuiltIn() {
        var services = new ServiceCollection();
        var options = new SchemataOptions();
        services.AddSchemataResources(options);
        var registry = new ResourceRegistry();
        var resource = new ResourceAttribute<SoftOverrideEntity, SoftOverrideEntity>();

        services.AddResource(resource, registry);

        var methods = registry.GetMethods(typeof(SoftOverrideEntity)).OrderBy(m => m.Verb).ToArray();

        Assert.Equal(3, methods.Length);
        Assert.Equal("expunge", methods[0].Verb);
        Assert.Equal(typeof(ExpungeHandler<SoftOverrideEntity>), methods[0].Handler);
        Assert.Equal("purge", methods[1].Verb);
        Assert.Equal(typeof(PurgeHandler<SoftOverrideEntity>), methods[1].Handler);
        Assert.Equal(ResourceMethodScope.Collection, methods[1].Scope);
        Assert.Equal("undelete", methods[2].Verb);
        Assert.Equal(typeof(SoftUndeleteHandler), methods[2].Handler);
        var response = await Run<SoftOverrideEntity, SoftUndeleteOverrideRequest, SoftOverrideEntity>(services, registry, "undelete", "softOverrideEntities/archived", new());
        Assert.Equal("override-restored", response.Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Purge_Envelope_Honors_The_Operations_Whitelist(bool enablePurge) {
        const string parent = "accounts/one";
        const string operationName = "operations/queued-purge";
        var services = new ServiceCollection();
        var options = new SchemataOptions();
        new SchemataResourceBuilder(options, services).Use<SoftEntity, SoftEntity, SoftEntity, SoftEntity>(null, resource => {
            resource.Operations = enablePurge
                ? [Operations.Get, Operations.List, Operations.Undelete, Operations.Expunge, Operations.Purge]
                : [Operations.Get, Operations.List, Operations.Undelete, Operations.Expunge];
        });
        services.AddSchemataResources(options);
        services.AddSchemataJsonSerializer(_ => { });
        services.AddSingleton(Mock.Of<IRepository<SoftEntity>>());
        services.AddSingleton(Mock.Of<ICacheProvider>());
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        JobContext? submission = null;
        scheduler.Setup(s => s.TriggerAsync<PurgeJob<SoftEntity>>(
                     It.IsAny<JobContext>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                 .Callback((JobContext context, AdviceContext _, CancellationToken _) => submission = context)
                 .ReturnsAsync(new SchemataJobExecution { CanonicalName = operationName, State = ExecutionState.Pending });
        services.AddSingleton(scheduler.Object);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<ResourceRegistry>();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var envelope = new ResourceMethodRequest<SoftEntity, PurgeResourceRequest<SoftEntity>, Operation>(
            "purge", null, new() { Filter = "*" }, null, Parent: parent);

        if (!enablePurge) {
            Assert.DoesNotContain(registry.GetMethods(typeof(SoftEntity)), method => method.Verb == "purge");
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.SendAsync<
                ResourceMethodRequest<SoftEntity, PurgeResourceRequest<SoftEntity>, Operation>, Operation>(envelope));
            Assert.Contains(typeof(ResourceMethodRequest<SoftEntity, PurgeResourceRequest<SoftEntity>, Operation>).FullName!,
                            error.Message, StringComparison.Ordinal);
            scheduler.VerifyNoOtherCalls();
            return;
        }

        var result = await dispatcher.SendAsync<
            ResourceMethodRequest<SoftEntity, PurgeResourceRequest<SoftEntity>, Operation>, Operation>(envelope);

        Assert.Equal(operationName, result.CanonicalName);
        Assert.False(result.Done);
        Assert.NotNull(submission);
        Assert.NotNull(submission.ArgsJson);
        var args = JsonSerializer.Deserialize<PurgeOperationArgs>(submission.ArgsJson, SchemataJson.Default);
        Assert.NotNull(args);
        Assert.Equal(parent, args.Parent);
        Assert.Equal("*", args.Filter);
        scheduler.Verify(s => s.TriggerAsync<PurgeJob<SoftEntity>>(
            It.IsAny<JobContext>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PreserveUserDeclaredPurge_WhenSoftDeletableResourceOverridesBuiltIn() {
        var services = new ServiceCollection();
        var options = new SchemataOptions();
        services.AddSchemataResources(options);
        var registry = new ResourceRegistry();
        var resource = new ResourceAttribute<SoftPurgeOverrideEntity, SoftPurgeOverrideEntity>();

        services.AddResource(resource, registry);

        var method = registry.GetMethods(typeof(SoftPurgeOverrideEntity)).Single(m => m.Verb == "purge");

        Assert.Equal(typeof(SoftPurgeHandler), method.Handler);
        Assert.Equal(ResourceMethodScope.Collection, method.Scope);
        var response = await Run<SoftPurgeOverrideEntity, SoftPurgeOverrideRequest, SoftPurgeResponse>(services, registry, "purge", null, new() { Filter = "*", Force = true });
        Assert.Equal("force:*", response.Name);
    }

    [Fact]
    public async Task Dispatch_An_Attributed_Instance_Verb() {
        var services = new ServiceCollection();
        var options = new SchemataOptions();
        services.AddSchemataResources(options);
        var registry = new ResourceRegistry();
        var resource = new ResourceAttribute<SingleVerbEntity, RunRequest>();

        services.AddResource(resource, registry);

        var methods    = registry.GetMethods(typeof(SingleVerbEntity));
        var registered = Assert.Single(methods);
        Assert.Equal("run", registered.Verb);
        Assert.Equal(typeof(RunHandler), registered.Handler);
        Assert.Equal(ResourceMethodScope.Instance, registered.Scope);
        var result = await Run<SingleVerbEntity, RunRequest, RunResponse>(services, registry, "run", "singleVerbEntities/one", new() { Amount = 7 });
        Assert.Equal(7, result.Value);
    }

    [Fact]
    public async Task Dispatch_A_Programmatic_Instance_Verb() {
        var services = new ServiceCollection();
        var options = new SchemataOptions();
        services.AddSchemataResources(options);
        var registry = new ResourceRegistry();
        var resource = new ResourceAttribute<PlainEntity, RunRequest> {
            Methods = [new("run", typeof(PlainRunHandler))],
        };

        services.AddResource(resource, registry);

        var methods    = registry.GetMethods(typeof(PlainEntity));
        var registered = Assert.Single(methods);
        Assert.Equal("run", registered.Verb);
        Assert.Equal(typeof(PlainRunHandler), registered.Handler);
        Assert.Equal(ResourceMethodScope.Instance, registered.Scope);
        AddRunDependencies(services);
        var result = await Run<PlainEntity, PlainRunRequest, RunResponse>(services, registry, "run", "accounts/one/results/one", new() { Amount = 7 });
        Assert.Equal(12, result.Value);
        Assert.Equal("accounts/one", result.Parent);
    }

    [Fact]
    public void StoreSameMethodMetadata_ForAttributeAndProgrammaticRegistration() {
        var attributeRegistry = new ResourceRegistry();
        new ServiceCollection().AddResource(new ResourceAttribute<SingleVerbEntity, RunRequest>(), attributeRegistry);

        var programmaticRegistry = new ResourceRegistry();
        new ServiceCollection().AddResource(new ResourceAttribute<PlainEntity, RunRequest> {
                                                Methods = [new("run", typeof(PlainRunHandler))],
                                            }, programmaticRegistry);

        var attributeMethod = Assert.Single(attributeRegistry.GetMethods(typeof(SingleVerbEntity)));
        var explicitMethod  = Assert.Single(programmaticRegistry.GetMethods(typeof(PlainEntity)));

        Assert.Equal(attributeMethod.Verb, explicitMethod.Verb);
        Assert.Equal(attributeMethod.Scope, explicitMethod.Scope);
        Assert.Equal(ResourceHttpMethod.Post, explicitMethod.Method);
    }

    [Fact]
    public async Task Dispatch_Collection_And_Instance_Verbs_Through_The_Same_Handler() {
        var services = new ServiceCollection();
        var options = new SchemataOptions();
        services.AddSchemataResources(options);
        var registry = new ResourceRegistry();
        var resource = new ResourceAttribute<MultiVerbEntity, RunRequest>();

        services.AddResource(resource, registry);

        var methods = registry.GetMethods(typeof(MultiVerbEntity)).OrderBy(m => m.Verb).ToArray();

        Assert.Equal(2, methods.Length);
        Assert.Equal("archive", methods[0].Verb);
        Assert.Equal(ResourceMethodScope.Instance, methods[0].Scope);
        Assert.Equal("batchCreate", methods[1].Verb);
        Assert.Equal(ResourceMethodScope.Collection, methods[1].Scope);
        var archive = await Run<MultiVerbEntity, RunRequest, RunResponse>(services, registry, "archive", "multiVerbEntities/one", new() { Amount = 7 });
        var batch = await Run<MultiVerbEntity, RunRequest, RunResponse>(services, registry, "batchCreate", null, new() { Amount = 11 });
        Assert.Equal(7, archive.Value);
        Assert.Equal(11, batch.Value);
    }

    [Fact]
    public void Throw_WhenHandlerDoesNotImplementRequiredInterface() {
        var services = new ServiceCollection();
        var options = new SchemataOptions();
        services.AddSchemataResources(options);
        var registry = new ResourceRegistry();
        var resource = new ResourceAttribute<InvalidHandlerEntity>();

        var ex
            = Assert.Throws<InvalidOperationException>(() => services.AddResource(resource, registry));

        Assert.Contains("IRequest", ex.Message, StringComparison.Ordinal);
        Assert.Contains("badVerb", ex.Message, StringComparison.Ordinal);
        using var provider = services.BuildServiceProvider();
        Assert.Null(registry.GetResource(typeof(InvalidHandlerEntity)));
        Assert.Null(provider.GetService<IRequestHandler<CreateResourceRequest<InvalidHandlerEntity, InvalidHandlerEntity, InvalidHandlerEntity>, CreateResultBase<InvalidHandlerEntity>>>());
    }

    [Fact]
    public async Task Repeated_Declaration_Dispatches_An_Attributed_Method_Once() {
        var services = new ServiceCollection();
        var options = new SchemataOptions();
        services.AddSchemataResources(options);
        var registry = new ResourceRegistry();

        services.AddResource(new ResourceAttribute<SingleVerbEntity, RunRequest>(), registry);
        services.AddResource(new ResourceAttribute<SingleVerbEntity, RunRequest>(), registry);

        var registered = Assert.Single(registry.GetMethods(typeof(SingleVerbEntity)));
        Assert.Equal("run", registered.Verb);
        var request = new RunRequest { Amount = 3 };
        var result = await Run<SingleVerbEntity, RunRequest, RunResponse>(services, registry, "run", "singleVerbEntities/one", request);
        Assert.Equal(3, result.Value);
        Assert.Equal(1, request.Calls);
    }

    [Fact]
    public void LeaveAnAttributedEntityUnregistered_UntilItIsAddedExplicitly() {
        var services = new ServiceCollection();
        var options = new SchemataOptions();
        services.AddSchemataResources(options);
        var registry = new ResourceRegistry();

        services.AddResource(new ResourceAttribute<PlainEntity>(), registry);

        Assert.NotNull(registry.GetResource(typeof(PlainEntity)));
        Assert.Null(registry.GetResource(typeof(ScanResource)));
    }

    [Fact]
    public void Share_One_Registry_Across_Builders_Over_The_Same_Options() {
        var schemata = new SchemataOptions();
        var services = new ServiceCollection();

        new SchemataResourceBuilder(schemata, services).AddResource<ScanResource>();
        new SchemataResourceBuilder(schemata, services).Use<PlainEntity, PlainEntity, PlainEntity, PlainEntity>();
        services.AddSchemataResources(schemata);

        using var provider = services.BuildServiceProvider();
        var       registry = provider.GetRequiredService<ResourceRegistry>();

        Assert.NotNull(registry.GetResource(typeof(ScanResource)));
        Assert.NotNull(registry.GetResource(typeof(PlainEntity)));
    }

    [Fact]
    public async Task SupplementedOperations_RemoveOnlyOwnedBuiltInMethodClosures() {
        var services = new ServiceCollection();
        var options = new SchemataOptions();
        var builder = new SchemataResourceBuilder(options, services);
        builder.Use<SoftEntity, SoftEntity, SoftEntity, SoftEntity>();
        builder.Use<SoftEntity, SoftEntity, SoftEntity, SoftEntity>(null, resource => {
            resource.Methods = [new("run", typeof(SoftRunHandler), ResourceMethodScope.Collection)];
        });
        builder.Use<SoftEntity, SoftEntity, SoftEntity, SoftEntity>(null, resource => resource.Operations = []);
        services.AddSchemataResources(options);
        AddRunDependencies(services);
        using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<IRequestDispatcher>();
        Assert.Equal("run", Assert.Single(provider.GetRequiredService<ResourceRegistry>().GetMethods(typeof(SoftEntity))).Verb);
        var response = await dispatcher.SendAsync<ResourceMethodRequest<SoftEntity, PlainRunRequest, RunResponse>, RunResponse>(
            new("run", null, new() { Amount = 7 }, null, Parent: "accounts/one"));
        Assert.Equal(12, response.Value);
        Assert.Equal("accounts/one", response.Parent);
        var expunge = await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.SendAsync<
            ResourceMethodRequest<SoftEntity, ExpungeResourceRequest<SoftEntity>, EmptyResourceResponse>, EmptyResourceResponse>(
                new("expunge", "accounts/one/softResults/archived", new(), null)));
        Assert.Contains(typeof(ResourceMethodRequest<SoftEntity, ExpungeResourceRequest<SoftEntity>, EmptyResourceResponse>).FullName!, expunge.Message, StringComparison.Ordinal);
        await AssertPurgeIsNotDispatched(dispatcher);
    }

    [Fact]
    public async Task ConflictingMethod_DoesNotReplaceTheInstalledConsumerHandler() {
        var services = new ServiceCollection();
        var options = new SchemataOptions();
        var builder = new SchemataResourceBuilder(options, services);
        builder.Use<PlainEntity, PlainEntity, PlainEntity, PlainEntity>(null, resource => {
            resource.Methods = [new("run", typeof(PlainRunHandler), ResourceMethodScope.Collection)];
        });
        Assert.Throws<InvalidOperationException>(() => builder.Use<PlainEntity, PlainEntity, PlainEntity, PlainEntity>(null,
            resource => resource.Methods = [new("run", typeof(RunHandler), ResourceMethodScope.Collection)]));
        services.AddSchemataResources(options);
        AddRunDependencies(services);
        using var provider = services.BuildServiceProvider();
        var response = await provider.GetRequiredService<IRequestDispatcher>().SendAsync<
            ResourceMethodRequest<PlainEntity, PlainRunRequest, RunResponse>, RunResponse>(
                new("run", null, new() { Amount = 9 }, null, Parent: "accounts/one"));
        Assert.Equal(14, response.Value);
        Assert.Equal("accounts/one", response.Parent);
        Assert.Equal(typeof(PlainRunHandler), Assert.Single(provider.GetRequiredService<ResourceRegistry>().GetMethods(typeof(PlainEntity))).Handler);
        Assert.Null(provider.GetService<IRequestHandler<RunRequest, RunResponse>>());
    }

    [Fact]
    public void LateBuiltInOverride_RejectsBeforeChangingTheInstalledMethod() {
        var services = new ServiceCollection();
        var options = new SchemataOptions();
        var builder = new SchemataResourceBuilder(options, services);
        builder.Use<SoftEntity, SoftEntity, SoftEntity, SoftEntity>();
        services.AddSchemataResources(options);
        Assert.Throws<InvalidOperationException>(() => builder.Use<SoftEntity, SoftEntity, SoftEntity, SoftEntity>(null,
            resource => resource.Methods = [new("purge", typeof(SoftPurgeHandler), ResourceMethodScope.Collection)]));
        using var provider = services.BuildServiceProvider();
        Assert.Null(provider.GetService<IRequestHandler<SoftPurgeOverrideRequest, SoftPurgeResponse>>());
        Assert.Equal(typeof(PurgeHandler<SoftEntity>), provider.GetRequiredService<ResourceRegistry>()
            .GetMethods(typeof(SoftEntity)).Single(method => method.Verb == "purge").Handler);
    }

    [Fact]
    public async Task SupplementedOperations_PreserveDerivedHandlerSharedByAnotherResource() {
        var host = WebApplication.CreateBuilder();
        SchemataOptions? options = null;
        host.UseSchemata(schema => {
            options = schema.Options;
            var resource = schema.UseResource();
            resource.Use<SoftEntity, SoftEntity, SoftEntity, SoftEntity>();
            resource.Use<PlainEntity, PlainEntity, PlainEntity, PlainEntity>(null, descriptor => {
                descriptor.Methods = [new("removeArchived", typeof(ExpungeHandler<SoftEntity>), ResourceMethodScope.Collection)];
            });
            new SchemataResourceBuilder(options, schema.Services).Use<SoftEntity, SoftEntity, SoftEntity, SoftEntity>(null,
                descriptor => descriptor.Operations = []);
        });
        var services = host.Services;
        var archived   = new SoftEntity { Name = "archived", CanonicalName = "accounts/one/softResults/archived", DeleteTime = new DateTime(2026, 1, 1) };
        var unit       = UnitOfWorkMock.Create();
        var repository = UnitOfWorkMock.Repository<SoftEntity>(unit);
        repository.Setup(r => r.SingleOrDefaultAsync(It.IsAny<Func<IQueryable<SoftEntity>, IQueryable<SoftEntity>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .Returns((Func<IQueryable<SoftEntity>, IQueryable<SoftEntity>> query, CancellationToken _, QueryOptions _) =>
                new ValueTask<SoftEntity?>(query(new[] { archived }.AsQueryable()).SingleOrDefault()));
        var mutation = new Mock<IResourceMutation<SoftEntity>>();
        mutation.Setup(m => m.DeleteAsync(archived, It.IsAny<IUnitOfWork?>(), Operations.Expunge, It.IsAny<CancellationToken>())).ReturnsAsync(MutationResult.Applied);
        services.AddSingleton(repository.Object);
        services.AddSingleton(mutation.Object);
        services.AddSingleton(Mock.Of<IRepository<PlainEntity>>());
        services.AddSingleton(Mock.Of<ICacheProvider>());
        await using var app = host.Build();
        using var scope = app.Services.CreateScope();
        var provider = scope.ServiceProvider;
        var registry = provider.GetRequiredService<ResourceRegistry>();
        Assert.Empty(registry.GetMethods(typeof(SoftEntity)));
        Assert.Equal("removeArchived", Assert.Single(registry.GetMethods(typeof(PlainEntity))).Verb);
        var dispatcher = provider.GetRequiredService<IRequestDispatcher>();
        await dispatcher.SendAsync<ResourceMethodRequest<PlainEntity, ExpungeResourceRequest<SoftEntity>, EmptyResourceResponse>, EmptyResourceResponse>(
            new("removeArchived", null, new() { CanonicalName = "accounts/one/softResults/archived" }, null, Parent: "accounts/one"));
        mutation.Verify(m => m.DeleteAsync(archived, unit.Object, Operations.Expunge, It.IsAny<CancellationToken>()), Times.Once);
        unit.Verify(u => u.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
        var expunge = await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.SendAsync<
            ResourceMethodRequest<SoftEntity, ExpungeResourceRequest<SoftEntity>, EmptyResourceResponse>, EmptyResourceResponse>(
                new("expunge", null, new(), null)));
        Assert.Contains(typeof(ResourceMethodRequest<SoftEntity, ExpungeResourceRequest<SoftEntity>, EmptyResourceResponse>).FullName!, expunge.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SupplementedOperations_AfterPublicHostFlush_PruneOwnedMethodsAndPreserveApplicationHandler() {
        var host = WebApplication.CreateBuilder();
        SchemataOptions? options = null;
        host.UseSchemata(schema => {
            options = schema.Options;
            schema.UseResource().Use<SoftEntity, SoftEntity, SoftEntity, SoftEntity>(null, resource => {
                resource.Methods = [new("run", typeof(SoftRunHandler), ResourceMethodScope.Collection)];
            });
            AddRunDependencies(schema.Services);
            new SchemataResourceBuilder(options, schema.Services).Use<SoftEntity, SoftEntity, SoftEntity, SoftEntity>(null,
                resource => resource.Operations = []);
        });
        var archived   = new SoftEntity { CanonicalName = "accounts/one/softResults/application", DeleteTime = new DateTime(2026, 1, 1) };
        var unit       = UnitOfWorkMock.Create();
        var repository = UnitOfWorkMock.Repository<SoftEntity>(unit);
        repository.Setup(r => r.SingleOrDefaultAsync(It.IsAny<Func<IQueryable<SoftEntity>, IQueryable<SoftEntity>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .Returns((Func<IQueryable<SoftEntity>, IQueryable<SoftEntity>> query, CancellationToken _, QueryOptions _) =>
                new ValueTask<SoftEntity?>(query(new[] { archived }.AsQueryable()).SingleOrDefault()));
        var mutation = new Mock<IResourceMutation<SoftEntity>>();
        mutation.Setup(m => m.DeleteAsync(archived, It.IsAny<IUnitOfWork?>(), Operations.Expunge, It.IsAny<CancellationToken>())).ReturnsAsync(MutationResult.Applied);
        var application = new ExpungeHandler<SoftEntity>(repository.Object, mutation.Object);
        host.Services.AddSingleton<IRequestHandler<ExpungeResourceRequest<SoftEntity>, EmptyResourceResponse>>(application);
        await using var app = host.Build();
        using var scope = app.Services.CreateScope();
        var provider = scope.ServiceProvider;
        var dispatcher = provider.GetRequiredService<IRequestDispatcher>();
        Assert.Equal("run", Assert.Single(provider.GetRequiredService<ResourceRegistry>().GetMethods(typeof(SoftEntity))).Verb);
        var response = await dispatcher.SendAsync<ResourceMethodRequest<SoftEntity, PlainRunRequest, RunResponse>, RunResponse>(
            new("run", null, new() { Amount = 11 }, null, Parent: "accounts/one"));
        Assert.Equal(16, response.Value);
        Assert.Equal("accounts/one", response.Parent);
        var expunge = await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.SendAsync<
            ResourceMethodRequest<SoftEntity, ExpungeResourceRequest<SoftEntity>, EmptyResourceResponse>, EmptyResourceResponse>(
                new("expunge", null, new(), null)));
        Assert.Contains(typeof(ResourceMethodRequest<SoftEntity, ExpungeResourceRequest<SoftEntity>, EmptyResourceResponse>).FullName!, expunge.Message, StringComparison.Ordinal);
        await AssertPurgeIsNotDispatched(dispatcher);
        // Undelete returns a nullable detail, while the envelope's compile-time response constraint is non-nullable.
        var undeleteEnvelopeType = typeof(ResourceMethodRequest<,,>).MakeGenericType(
            typeof(SoftEntity), typeof(UndeleteResourceRequest<SoftEntity, SoftEntity>), typeof(SoftEntity));
        var undeleteEnvelope = Activator.CreateInstance(undeleteEnvelopeType, "undelete", archived.CanonicalName,
            new UndeleteResourceRequest<SoftEntity, SoftEntity>(), null, null);
        var sendUndelete = typeof(IRequestDispatcher).GetMethod(nameof(IRequestDispatcher.SendAsync))!
            .MakeGenericMethod(undeleteEnvelopeType, typeof(SoftEntity));
        var undelete = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            (Task)sendUndelete.Invoke(dispatcher, [undeleteEnvelope, CancellationToken.None])!);
        Assert.Contains(undeleteEnvelopeType.FullName!, undelete.Message, StringComparison.Ordinal);
        Assert.Empty(provider.GetServices<IRequestPipelineAdvisor<ResourceMethodRequest<SoftEntity, ExpungeResourceRequest<SoftEntity>, EmptyResourceResponse>, EmptyResourceResponse>>());
        Assert.Empty(provider.GetServices<IResourceMethodAdvisor<SoftEntity, ExpungeResourceRequest<SoftEntity>, EmptyResourceResponse>>());
        await dispatcher.SendAsync<ExpungeResourceRequest<SoftEntity>, EmptyResourceResponse>(new() { CanonicalName = "accounts/one/softResults/application" });
        mutation.Verify(m => m.DeleteAsync(archived, unit.Object, Operations.Expunge, It.IsAny<CancellationToken>()), Times.Once);
        unit.Verify(u => u.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    private static async Task AssertPurgeIsNotDispatched(IRequestDispatcher dispatcher) {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.SendAsync<
            ResourceMethodRequest<SoftEntity, PurgeResourceRequest<SoftEntity>, Operation>, Operation>(
                new("purge", null, new() { Filter = "*" }, null, Parent: "accounts/one")));
        Assert.Contains(typeof(ResourceMethodRequest<SoftEntity, PurgeResourceRequest<SoftEntity>, Operation>).FullName!,
                        error.Message, StringComparison.Ordinal);
    }

    private static async Task<TResponse> Run<TEntity, TRequest, TResponse>(IServiceCollection services,
        ResourceRegistry registry, string verb, string? name, TRequest request)
        where TEntity : class, ICanonicalName, new()
        where TRequest : class, IRequest<TResponse>, IRequestPrincipal
        where TResponse : class, ICanonicalName {
        var repository = new Mock<IRepository<TEntity>>();
        repository.Setup(r => r.SingleOrDefaultAsync(It.IsAny<Func<IQueryable<TEntity>, IQueryable<TEntity>>>(),
            It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>())).Returns(new ValueTask<TEntity?>(new TEntity { CanonicalName = name }));
        services.TryAddSingleton(repository.Object);
        services.TryAddSingleton(Mock.Of<ICacheProvider>());
        services.Replace(ServiceDescriptor.Singleton(registry));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
            .SendAsync<ResourceMethodRequest<TEntity, TRequest, TResponse>, TResponse>(new(verb, name, request, null));
    }

    private static void AddRunDependencies(IServiceCollection services) {
        var repository = new Mock<IRepository<PlainEntity>>();
        repository.Setup(r => r.SingleOrDefaultAsync(It.IsAny<Func<IQueryable<PlainEntity>, IQueryable<PlainEntity>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .Returns(new ValueTask<PlainEntity?>(new PlainEntity { Value = 5 }));
        services.AddSingleton(repository.Object);
        services.AddSingleton(Mock.Of<IRepository<SoftEntity>>());
        services.AddSingleton(Mock.Of<ICacheProvider>());
    }


    #region Nested type: InvalidHandlerEntity

    [ResourceMethod("badVerb", typeof(NotAHandler))]
    [CanonicalName("invalidHandlerEntities/{invalid_handler_entity}")]
    public sealed class InvalidHandlerEntity : ICanonicalName
    {
        #region ICanonicalName Members

        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }

        #endregion
    }

    #endregion

    #region Nested type: MultiVerbEntity

    [ResourceMethod("archive", typeof(RunHandler))]
    [ResourceMethod("batchCreate", typeof(RunHandler), ResourceMethodScope.Collection)]
    [CanonicalName("multiVerbEntities/{multi_verb_entity}")]
    public sealed class MultiVerbEntity : ICanonicalName
    {
        #region ICanonicalName Members

        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }

        #endregion
    }

    #endregion

    #region Nested type: NotAHandler

    public sealed class NotAHandler;

    #endregion

    #region Nested type: PlainEntity

    [CanonicalName("accounts/{account}/results/{result}")]
    public sealed class PlainEntity : ICanonicalName
    {
        public string? Account { get; set; }

        #region ICanonicalName Members

        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
        public int Value { get; set; }

        #endregion
    }

    #endregion

    #region Nested type: PlainRunHandler

    public sealed class PlainRunHandler(IRepository<PlainEntity> repository) : IRequestHandler<PlainRunRequest, RunResponse>
    {
        #region IRequestHandler<PlainRunRequest,RunResponse> Members

        public async Task<RunResponse> HandleAsync(
            PlainRunRequest request,
AdviceContext context,
            CancellationToken ct = default
        ) {
            var entity = await repository.SingleOrDefaultAsync(q => q, ct);
            return new RunResponse { Value = entity!.Value + request.Amount, CanonicalName = "accounts/one/results/total" };
        }

        #endregion
    }

    #endregion

    public sealed class SoftRunHandler(IRepository<PlainEntity> repository) : IRequestHandler<PlainRunRequest, RunResponse>
    {
        public async Task<RunResponse> HandleAsync(
            PlainRunRequest request,
            AdviceContext context,
            CancellationToken ct = default
        ) {
            var entity = await repository.SingleOrDefaultAsync(q => q, ct);
            return new RunResponse { Value = entity!.Value + request.Amount, CanonicalName = "accounts/one/softResults/total" };
        }
    }

    #region Nested type: PlainRunRequest

    public sealed class PlainRunRequest : IRequest<RunResponse>, IRequestPrincipal, ICanonicalName
    {
        public string?          Name          { get; set; }
        public string?          CanonicalName { get; set; }
        public ClaimsPrincipal? Principal     { get; set; }
        public int Amount { get; set; }
    }

    #endregion

    #region Nested type: RunHandler

    public sealed class RunHandler : IRequestHandler<RunRequest, RunResponse>
    {
        #region IRequestHandler<RunRequest,RunResponse> Members

        public Task<RunResponse> HandleAsync(
            RunRequest        request,
AdviceContext context,
            CancellationToken ct = default
        ) {
            request.Calls++;
            return Task.FromResult(new RunResponse { Value = request.Amount });
        }

        #endregion
    }

    #endregion

    #region Nested type: RunRequest

    public sealed class RunRequest : IRequest<RunResponse>, IRequestPrincipal, ICanonicalName
    {
        public int Amount { get; set; }
        public int Calls { get; set; }

        public string?          Name          { get; set; }
        public string?          CanonicalName { get; set; }
        public ClaimsPrincipal? Principal     { get; set; }
    }

    #endregion

    #region Nested type: RunResponse

    public sealed class RunResponse : ICanonicalName, IChild
    {
        #region ICanonicalName Members

        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
        public int Value { get; set; }
        public string? Parent { get; set; }

        #endregion
    }

    #endregion

    #region Nested type: ScanResource

    [Resource<ScanResource>]
    [CanonicalName("scanResources/{scan_resource}")]
    public sealed class ScanResource : ICanonicalName
    {
        #region ICanonicalName Members

        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }

        #endregion
    }

    #endregion

    #region Nested type: SingleVerbEntity

    [ResourceMethod("run", typeof(RunHandler))]
    [CanonicalName("singleVerbEntities/{single_verb_entity}")]
    public sealed class SingleVerbEntity : ICanonicalName
    {
        #region ICanonicalName Members

        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }

        #endregion
    }

    #endregion

    #region Nested type: SoftEntity

    [CanonicalName("accounts/{account}/softResults/{result}")]
    public sealed class SoftEntity : ICanonicalName, ISoftDelete
    {
        public string? Account { get; set; }

        #region ICanonicalName Members

        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }

        #endregion

        #region ISoftDelete Members

        public DateTime? DeleteTime { get; set; }
        public DateTime? PurgeTime  { get; set; }

        #endregion
    }

    #endregion

    #region Nested type: SoftOverrideEntity

    [ResourceMethod("undelete", typeof(SoftUndeleteHandler))]
    [CanonicalName("softOverrideEntities/{soft_override_entity}")]
    public sealed class SoftOverrideEntity : ICanonicalName, ISoftDelete
    {
        #region ICanonicalName Members

        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }

        #endregion

        #region ISoftDelete Members

        public DateTime? DeleteTime { get; set; }
        public DateTime? PurgeTime  { get; set; }

        #endregion
    }

    #endregion

    #region Nested type: SoftPurgeHandler

    public sealed class SoftPurgeHandler : IRequestHandler<SoftPurgeOverrideRequest, SoftPurgeResponse>
    {
        #region IRequestHandler<SoftPurgeOverrideRequest,SoftPurgeResponse> Members

        public Task<SoftPurgeResponse> HandleAsync(
            SoftPurgeOverrideRequest request,
AdviceContext context,
            CancellationToken        ct = default
        ) {
            return Task.FromResult(new SoftPurgeResponse { Name = $"{(request.Force ? "force" : "preview")}:{request.Filter}" });
        }

        #endregion
    }

    #endregion

    #region Nested type: SoftPurgeOverrideEntity

    [ResourceMethod("purge", typeof(SoftPurgeHandler), ResourceMethodScope.Collection)]
    [CanonicalName("softPurgeOverrideEntities/{soft_purge_override_entity}")]
    public sealed class SoftPurgeOverrideEntity : ICanonicalName, ISoftDelete
    {
        #region ICanonicalName Members

        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }

        #endregion

        #region ISoftDelete Members

        public DateTime? DeleteTime { get; set; }
        public DateTime? PurgeTime  { get; set; }

        #endregion
    }

    #endregion

    #region Nested type: SoftPurgeOverrideRequest

    public sealed class SoftPurgeOverrideRequest : IRequest<SoftPurgeResponse>, IRequestPrincipal, ICanonicalName
    {
        public string?          Name          { get; set; }
        public string?          CanonicalName { get; set; }
        public ClaimsPrincipal? Principal     { get; set; }
        public string?          Filter        { get; set; }
        public bool             Force         { get; set; }
    }

    #endregion

    #region Nested type: SoftPurgeResponse

    public sealed class SoftPurgeResponse : ICanonicalName
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    #endregion

    #region Nested type: SoftUndeleteHandler

    public sealed class SoftUndeleteHandler : IRequestHandler<SoftUndeleteOverrideRequest, SoftOverrideEntity>
    {
        #region IRequestHandler<SoftUndeleteOverrideRequest,SoftOverrideEntity> Members

        public Task<SoftOverrideEntity> HandleAsync(
            SoftUndeleteOverrideRequest request,
AdviceContext context,
            CancellationToken           ct = default
        ) {
            return Task.FromResult(new SoftOverrideEntity { Name = "override-restored" });
        }

        #endregion
    }

    #endregion

    #region Nested type: SoftUndeleteOverrideRequest

    public sealed class SoftUndeleteOverrideRequest : IRequest<SoftOverrideEntity>, IRequestPrincipal, ICanonicalName
    {
        public string?          Name          { get; set; }
        public string?          CanonicalName { get; set; }
        public ClaimsPrincipal? Principal     { get; set; }
    }

    #endregion
}
