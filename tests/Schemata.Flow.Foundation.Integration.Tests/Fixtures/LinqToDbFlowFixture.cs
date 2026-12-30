using System;
using System.Collections.Generic;
using System.Threading;
using System.IO;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Schemata.Entity.LinqToDB;
using Schemata.Entity.Repository;
using Schemata.Event.Foundation.Entities;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;

namespace Schemata.Flow.Foundation.Integration.Tests.Fixtures;

public sealed class LinqToDbFlowFixture : IAsyncLifetime, IFlowIntegrationFixture
{
    private readonly string _dbPath = $"{Guid.NewGuid():n}.db";
    private readonly string _effectsDbPath = $"{Guid.NewGuid():n}.db";

    private ServiceProvider? _root;

    public Action<IServiceCollection>? ConfigureServices { get; init; }

    public HashSet<FlowCatchKind> CatchKinds { get; } = [];

    #region IAsyncLifetime Members

    public async Task InitializeAsync() {
        var schema = new MappingSchema();
        schema.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());

        var services = new ServiceCollection();
        var options  = new DataOptions().UseSQLite($"Data Source={_dbPath}").UseMappingSchema(schema);
        services.TryAddScoped(_ => new TestDataConnection(options));
        services.TryAddSingleton<Func<TestDataConnection>>(_ => () => new(options));
        services.AddRepository<Order, LinqToDbRepository<TestDataConnection, Order>>();
        services.AddRepository<SchemataProcess, LinqToDbRepository<TestDataConnection, SchemataProcess>>();
        var effectOptions = new DataOptions().UseSQLite($"Data Source={_effectsDbPath}").UseMappingSchema(schema);
        services.TryAddSingleton<Func<EffectDataConnection>>(_ => () => new(effectOptions));
        services.AddRepository<SchemataFlowEffectIntent, LinqToDbRepository<EffectDataConnection, SchemataFlowEffectIntent>>();
        services.AddRepository<SchemataEventSubscription, LinqToDbRepository<TestDataConnection, SchemataEventSubscription>>();
        services.AddRepository<SchemataProcessToken, LinqToDbRepository<TestDataConnection, SchemataProcessToken>>();
        services.AddRepository<SchemataProcessTransition, LinqToDbRepository<TestDataConnection, SchemataProcessTransition>>();
        services.AddRepository<SchemataProcessSource, LinqToDbRepository<TestDataConnection, SchemataProcessSource>>();
        services.AddRepository<SchemataProcessCompensation, LinqToDbRepository<TestDataConnection, SchemataProcessCompensation>>();
        services.AddRepository<SchemataProcessParticipant, LinqToDbRepository<TestDataConnection, SchemataProcessParticipant>>();
        services.AddScoped<IUnitOfWork<TestDataConnection>, LinqToDbUnitOfWork<TestDataConnection>>();
        FlowFixtureServices.AddResourceTypeResolver(
            services, typeof(Order), typeof(SchemataProcess), typeof(SchemataProcessToken), typeof(SchemataEventSubscription));
        FlowFixtureServices.AddFlowServices(services);
        services.AddSingleton<StampCaptureObserver>();
        services.AddSingleton<IProcessLifecycleObserver>(provider => provider.GetRequiredService<StampCaptureObserver>());
        ConfigureServices?.Invoke(services);
        var catches = new Mock<IFlowCatchHandler>();
        catches.Setup(handler => handler.Handles(It.IsAny<FlowCatchKind>())).Returns<FlowCatchKind>(CatchKinds.Contains);
        catches.Setup(handler => handler.ArmAsync(It.IsAny<FlowTransitionContext>(), It.IsAny<CancellationToken>())).Returns(ValueTask.CompletedTask);
        services.AddSingleton(catches.Object);

        _root = services.BuildServiceProvider();

        using (var scope = _root.CreateScope()) {
            var connection = scope.ServiceProvider.GetRequiredService<TestDataConnection>();
            connection.CreateTable<Order>(tableOptions: TableOptions.CreateIfNotExists);
            connection.CreateTable<SchemataProcess>(tableOptions: TableOptions.CreateIfNotExists);
            connection.CreateTable<SchemataEventSubscription>(tableOptions: TableOptions.CreateIfNotExists);
            connection.Execute("CREATE INDEX IF NOT EXISTS \"IX_SchemataProcesses_Idempotency\" ON \"SchemataProcesses\" (\"DefinitionName\", \"IdempotencyKey\")");
            connection.CreateTable<SchemataProcessToken>(tableOptions: TableOptions.CreateIfNotExists);
            connection.CreateTable<SchemataProcessTransition>(tableOptions: TableOptions.CreateIfNotExists);
            connection.CreateTable<SchemataProcessSource>(tableOptions: TableOptions.CreateIfNotExists);
            connection.Execute("CREATE INDEX IF NOT EXISTS \"IX_SchemataProcessSources_Token\" ON \"SchemataProcessSources\" (\"Process\", \"Token\", \"Name\") WHERE \"Token\" IS NOT NULL");
            connection.Execute("CREATE INDEX IF NOT EXISTS \"IX_SchemataProcessSources_Process\" ON \"SchemataProcessSources\" (\"Process\", \"Name\") WHERE \"Token\" IS NULL");
            connection.CreateTable<SchemataProcessCompensation>(tableOptions: TableOptions.CreateIfNotExists);
            connection.CreateTable<SchemataProcessParticipant>(tableOptions: TableOptions.CreateIfNotExists);
        }

        using (var effects = new EffectDataConnection(effectOptions)) {
            effects.CreateTable<SchemataFlowEffectIntent>(tableOptions: TableOptions.CreateIfNotExists);
            effects.Execute("CREATE UNIQUE INDEX IF NOT EXISTS \"IX_SchemataFlowEffectIntents_RequestId\" ON \"SchemataFlowEffectIntents\" (\"RequestId\")");
        }

        await FlowFixtureServices.RegisterProcessesAsync(_root);
    }

    public async Task DisposeAsync() {
        _root?.Dispose();
        foreach (var path in new[] { _dbPath, _effectsDbPath }) {
            using var connection = new SqliteConnection($"Data Source={path}");
            SqliteConnection.ClearPool(connection);

            if (File.Exists(path)) File.Delete(path);
        }
    }

    #endregion

    public IServiceScope CreateScope() { return _root!.CreateScope(); }

    private sealed class EffectDataConnection(DataOptions options) : DataConnection(options);
}
