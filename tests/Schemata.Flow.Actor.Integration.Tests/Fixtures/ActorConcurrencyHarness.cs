using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Schemata.Abstractions.Resource;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Flow.StateMachine.Extensions;
using Schemata.Dispatch.Advisors;
using CompleteActivityRequest = Schemata.Flow.Foundation.Commands.CompleteActivityRequest;

namespace Schemata.Flow.Actor.Integration.Tests.Fixtures;

/// <summary>
///     Builds a Flow host over a shared-cache in-memory SQLite database, with or without the
///     Flow.Actor bridge installed.
/// </summary>
/// <remarks>
///     The anchor connection keeps the database alive; independently scoped contexts open their own
///     connections so overlapping operations can compete for the same write transaction.
/// </remarks>
public sealed class ActorConcurrencyHarness : IAsyncDisposable
{
    public required SqliteConnection                Connection  { get; init; }
    public required IHost                           Application { get; init; }
    public required RecordingCompleteActivityAdvisor Advisor     { get; init; }

    public IServiceProvider Root => Application.Services;

    public static async Task<ActorConcurrencyHarness> BuildAsync(
        bool withActor, Func<FlowTransitionContext, CancellationToken, ValueTask>? armCatch = null
    ) {
        var connectionString = $"Data Source=file:{Guid.NewGuid():n}?mode=memory&cache=shared;Default Timeout=2";
        var connection       = new SqliteConnection(connectionString);
        connection.Open();

        var hostBuilder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var services = hostBuilder.Services;
        Schemata.Tests.Shared.FlowTestCreation.Register(services);
        services.AddLogging();
        services.AddDbContextFactory<TestDbContext>(options => options
                     .UseSqlite(connectionString)
                     .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataProcess, EfCoreRepository<TestDbContext, SchemataProcess>>();
        services.AddRepository<SchemataProcessToken, EfCoreRepository<TestDbContext, SchemataProcessToken>>();
        services.AddRepository<SchemataProcessTransition, EfCoreRepository<TestDbContext, SchemataProcessTransition>>();
        services.AddRepository<SchemataProcessSource, EfCoreRepository<TestDbContext, SchemataProcessSource>>();
        services.AddRepository<SchemataProcessCompensation, EfCoreRepository<TestDbContext, SchemataProcessCompensation>>();
        services.AddScoped<IUnitOfWork<TestDbContext>, EfCoreUnitOfWork<TestDbContext>>();
        var registry = new ResourceRegistry();
        foreach (var type in new[] {
                     typeof(SchemataProcess), typeof(SchemataProcessToken), typeof(SchemataProcessTransition),
                     typeof(SchemataProcessSource), typeof(SchemataProcessCompensation),
                 }) {
            registry.Add(new(type), []);
        }

        services.TryAddSingleton(registry);
        services.TryAddSingleton<IResourceTypeResolver, DefaultResourceTypeResolver>();
        services.AddSingleton<IFlowCatchHandler>(new PermissiveFlowCatchHandler(armCatch));

        var advisor = new RecordingCompleteActivityAdvisor();
        services.AddSingleton<IRequestPipelineAdvisor<CompleteActivityRequest, ProcessSnapshot>>(advisor);

        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        var flow    = builder.UseFlow().Use<ConcurrentActivityProcess>().UseStateMachine();
        if (withActor) {
            builder.UseActor();
            flow.UseActor();
        }

        builder.Invoke(services);

        var application = hostBuilder.Build();

        await using (var scope = application.Services.CreateAsyncScope()) {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            await db.Database.EnsureCreatedAsync();
        }

        await application.StartAsync();
        return new() { Connection = connection, Application = application, Advisor = advisor };
    }

    #region IAsyncDisposable Members

    public async ValueTask DisposeAsync() {
        Exception? failure = null;
        try { await Application.StopAsync(); }
        catch (Exception error) { failure = error; }
        try { Application.Dispose(); }
        catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
        try { await Connection.DisposeAsync(); }
        catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    #endregion
}
