using System;
using System.Collections;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Runtime;

namespace Schemata.Flow.Foundation;

/// <summary>
///     Default <see cref="IFlowEffectRecorder" /> over the Schemata repository persistence
///     (<see cref="IRepository{TEntity}" />). Each intent write commits in an independent
///     <see cref="IServiceScopeFactory" /> scope decoupled from the outer process transition unit of
///     work so recorded, completed, and outcome-unknown intents survive outer rollbacks.
/// </summary>
/// <typeparam name="TEffectIntent">The persisted effect-intent entity type registered by the host.</typeparam>
public sealed class RepositoryFlowEffectRecorder<TEffectIntent>(
    IServiceScopeFactory scopes
) : IFlowEffectRecorder
    where TEffectIntent : SchemataFlowEffectIntent, new()
{
    #region IFlowEffectRecorder Members

    public async ValueTask<long> CountIntentsAsync(string token, CancellationToken ct) {
        await using var scope = scopes.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<TEffectIntent>>();
        return await repository.LongCountAsync(
            query => query.Where(row => row.Token == token && row.State == FlowEffectState.Completed), ct);
    }

    public async ValueTask<FlowEffectIntent> RecordIntentAsync(
        FlowEffectIntent  intent,
        IUnitOfWork       unitOfWork,
        CancellationToken ct
    ) {
        var queue = FlowEffectSettlementQueue.TryGet(unitOfWork);
        if (queue is not null && queue.TryGetPending(intent.RequestId, out var pending) && pending is not null) {
            return pending;
        }

        await using var scope = scopes.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<TEffectIntent>>();
        var existing = await repository.FirstOrDefaultAsync(
            query => query.Where(row => row.RequestId == intent.RequestId), ct);
        if (existing is not null) {
            return new() {
                RequestId  = existing.RequestId,
                Process    = existing.Process,
                Token      = existing.Token,
                Task       = existing.Task,
                State      = existing.State,
                IsExisting = true,
            };
        }

        // SQLite holds a single-writer database lock for the lifetime of an open outer
        // transaction, so committing a second connection inside that window self-deadlocks; defer
        // the independent insert until the outer unit of work commits or rolls back.
        if (queue is not null && await IsSingleWriterTransactionAsync(scope.ServiceProvider, unitOfWork)) {
            queue.TrackPending(intent, cancel => PersistIntentAsync(intent, cancel));
            return intent;
        }

        await PersistIntentAsync(scope.ServiceProvider, intent, ct);
        return intent;
    }

    public ValueTask RecordCompletionAsync(string requestId, IUnitOfWork unitOfWork, CancellationToken ct) {
        return new(SettleForUnitOfWorkAsync(requestId, FlowEffectState.Completed, unitOfWork, ct));
    }

    public ValueTask RecordOutcomeUnknownAsync(string requestId, IUnitOfWork unitOfWork, CancellationToken ct) {
        return new(SettleForUnitOfWorkAsync(requestId, FlowEffectState.OutcomeUnknown, unitOfWork, ct));
    }

    #endregion

    private async Task SettleForUnitOfWorkAsync(
        string            requestId,
        FlowEffectState   state,
        IUnitOfWork       unitOfWork,
        CancellationToken ct
    ) {
        var queue = FlowEffectSettlementQueue.TryGet(unitOfWork);
        if (queue is not null) {
            await using var scope = scopes.CreateAsyncScope();
            if (await IsSingleWriterTransactionAsync(scope.ServiceProvider, unitOfWork)) {
                queue.SetPendingState(requestId, state);
                queue.Enqueue(cancel => SettleAsync(requestId, state, cancel));
                return;
            }

            await SettleAsync(scope.ServiceProvider, requestId, state, ct);
            return;
        }

        await SettleAsync(requestId, state, ct);
    }

    private async Task PersistIntentAsync(FlowEffectIntent intent, CancellationToken ct) {
        await using var scope = scopes.CreateAsyncScope();
        await PersistIntentAsync(scope.ServiceProvider, intent, ct);
    }

    private static async Task PersistIntentAsync(IServiceProvider provider, FlowEffectIntent intent, CancellationToken ct) {
        var mutation = provider.GetRequiredService<IResourceMutation<TEffectIntent>>();
        var row = new TEffectIntent {
            RequestId = intent.RequestId,
            Process   = intent.Process,
            Token     = intent.Token,
            Task      = intent.Task,
            State     = FlowEffectState.Recorded,
        };
        await mutation.CreateAsync(row, transaction: null, ct);
    }

    private async Task SettleAsync(string requestId, FlowEffectState state, CancellationToken ct) {
        await using var scope = scopes.CreateAsyncScope();
        await SettleAsync(scope.ServiceProvider, requestId, state, ct);
    }

    private static async Task SettleAsync(
        IServiceProvider  provider,
        string            requestId,
        FlowEffectState   state,
        CancellationToken ct
    ) {
        var repository = provider.GetRequiredService<IRepository<TEffectIntent>>();
        var row = await repository.FirstOrDefaultAsync(
            query => query.Where(r => r.RequestId == requestId), ct);
        if (row is null) {
            return;
        }

        row.State = state;
        var mutation = provider.GetRequiredService<IResourceMutation<TEffectIntent>>();
        await mutation.UpdateAsync(row, transaction: null, ct: ct);
    }

    private static async ValueTask<bool> IsSingleWriterTransactionAsync(IServiceProvider provider, IUnitOfWork unitOfWork) {
        var contextType = FindUnitOfWorkContextType(unitOfWork.GetType());
        if (contextType is null) {
            return false;
        }

        if (provider.GetService(contextType) is { } scopedContext) {
            return HasSqliteProvider(scopedContext);
        }

        if (TryInspectDataOptions(provider, contextType) is { } fromOptions) {
            return fromOptions;
        }

        if (TryInspectDbContextOptions(provider, contextType) is { } fromEfOptions) {
            return fromEfOptions;
        }

        if (provider.GetService(typeof(Func<>).MakeGenericType(contextType)) is Delegate factory) {
            var created = factory.DynamicInvoke();
            try {
                return created is not null && HasSqliteProvider(created);
            } finally {
                await DisposeCreatedAsync(created);
            }
        }

        if (FindEfCoreFactory(provider, contextType) is { } efFactory
         && efFactory.GetType().GetMethod("CreateDbContext", Type.EmptyTypes)?.Invoke(efFactory, null) is { } createdEf) {
            try {
                return HasSqliteProvider(createdEf);
            } finally {
                await DisposeCreatedAsync(createdEf);
            }
        }

        return false;
    }

    private static bool HasSqliteProvider(object context) {
        var database = AppDomainTypeCache.GetProperty(context.GetType(), "Database")?.GetValue(context);
        if (database is not null
         && AppDomainTypeCache.GetProperty(database.GetType(), "ProviderName")?.GetValue(database) is string efProvider
         && efProvider.Contains("Sqlite", StringComparison.OrdinalIgnoreCase)) {
            return true;
        }

        var dataProvider = AppDomainTypeCache.GetProperty(context.GetType(), "DataProvider")?.GetValue(context);
        return dataProvider is not null
            && AppDomainTypeCache.GetProperty(dataProvider.GetType(), "Name")?.GetValue(dataProvider) is string linqProvider
            && linqProvider.Contains("SQLite", StringComparison.OrdinalIgnoreCase);
    }

    private static bool? TryInspectDataOptions(IServiceProvider provider, Type contextType) {
        var dataConnectionType = FindBaseType(contextType, "LinqToDB.Data.DataConnection");
        if (dataConnectionType is null) {
            return null;
        }

        var linqAssembly    = dataConnectionType.Assembly;
        var dataOptionsType = linqAssembly.GetType("LinqToDB.DataOptions");
        var genericType     = linqAssembly.GetType("LinqToDB.DataOptions`1");
        if (genericType is not null
         && provider.GetService(genericType.MakeGenericType(contextType)) is { } typedOptions
         && AppDomainTypeCache.GetProperty(typedOptions.GetType(), "Options")?.GetValue(typedOptions) is { } innerOptions) {
            return HasSqliteDataOptions(innerOptions);
        }

        if (dataOptionsType is not null && provider.GetService(dataOptionsType) is { } plainOptions) {
            return HasSqliteDataOptions(plainOptions);
        }

        return null;
    }

    private static bool HasSqliteDataOptions(object dataOptions) {
        var connection = AppDomainTypeCache.GetProperty(dataOptions.GetType(), "ConnectionOptions")?.GetValue(dataOptions);
        if (connection is null) {
            return false;
        }

        if (AppDomainTypeCache.GetProperty(connection.GetType(), "ProviderName")?.GetValue(connection) is string providerName
         && providerName.Contains("SQLite", StringComparison.OrdinalIgnoreCase)) {
            return true;
        }

        var dataProvider = AppDomainTypeCache.GetProperty(connection.GetType(), "DataProvider")?.GetValue(connection);
        return dataProvider is not null
            && AppDomainTypeCache.GetProperty(dataProvider.GetType(), "Name")?.GetValue(dataProvider) is string name
            && name.Contains("SQLite", StringComparison.OrdinalIgnoreCase);
    }

    private static bool? TryInspectDbContextOptions(IServiceProvider provider, Type contextType) {
        var dbContextType = FindBaseType(contextType, "Microsoft.EntityFrameworkCore.DbContext");
        if (dbContextType is null) {
            return null;
        }

        var genericOptionsType = dbContextType.Assembly.GetType("Microsoft.EntityFrameworkCore.DbContextOptions`1");
        if (genericOptionsType is null
         || provider.GetService(genericOptionsType.MakeGenericType(contextType)) is not { } options) {
            return null;
        }

        if (AppDomainTypeCache.GetProperty(options.GetType(), "Extensions")?.GetValue(options) is not IEnumerable extensions) {
            return null;
        }

        foreach (var extension in extensions) {
            if (extension is not null && extension.GetType().Name.Contains("Sqlite", StringComparison.OrdinalIgnoreCase)) {
                return true;
            }
        }

        return false;
    }

    private static object? FindEfCoreFactory(IServiceProvider provider, Type contextType) {
        var dbContextType = FindBaseType(contextType, "Microsoft.EntityFrameworkCore.DbContext");
        var factoryType   = dbContextType?.Assembly.GetType("Microsoft.EntityFrameworkCore.IDbContextFactory`1");
        return factoryType is null ? null : provider.GetService(factoryType.MakeGenericType(contextType));
    }

    private static Type? FindBaseType(Type type, string fullName) {
        for (var current = type; current is not null; current = current.BaseType) {
            if (current.FullName == fullName) {
                return current;
            }
        }

        return null;
    }

    private static async ValueTask DisposeCreatedAsync(object? instance) {
        switch (instance) {
            case IAsyncDisposable asyncDisposable:
                await asyncDisposable.DisposeAsync();
                break;
            case IDisposable disposable:
                disposable.Dispose();
                break;
        }
    }

    private static Type? FindUnitOfWorkContextType(Type unitOfWorkType) {
        foreach (var iface in unitOfWorkType.GetInterfaces()) {
            if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IUnitOfWork<>)) {
                return iface.GetGenericArguments()[0];
            }
        }

        return null;
    }
}
