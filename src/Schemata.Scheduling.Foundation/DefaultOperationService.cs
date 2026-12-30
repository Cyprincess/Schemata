using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Entity.Repository;
using Schemata.Dispatch;
using Schemata.Scheduling.Foundation.Settlement;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Scheduling.Skeleton.Services;

namespace Schemata.Scheduling.Foundation;

/// <summary>
///     Polling implementation of <see cref="IOperationService" /> backed by persisted execution rows.
/// </summary>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
/// <typeparam name="TExecution">The persisted execution entity type registered by the host.</typeparam>
public sealed class DefaultOperationService<TJob, TExecution> : IOperationService
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    static DefaultOperationService() {
        SchedulingLocalization.EnsureRegistered();
    }

    private readonly IServiceProvider _services;
    private readonly IMessageExecutionScopeRunner _runner;
    private readonly IOptions<SchemataSchedulingOptions> _options;
    private readonly IActiveExecutionRegistry _executions;
    private readonly TimeProvider _time;

    /// <summary>Initializes the service with scoped execution storage and scheduler coordination.</summary>
    /// <param name="services">Provider used to capture and restore operation execution context.</param>
    /// <param name="options">Scheduling options that configure the polling interval.</param>
    /// <param name="time">Clock used for terminal execution timestamps.</param>
    public DefaultOperationService(
        IServiceProvider services,
        IOptions<SchemataSchedulingOptions> options,
        TimeProvider? time = null
    ) {
        _services = services;
        _runner = services.GetRequiredService<IMessageExecutionScopeRunner>();
        _options = options;
        _executions = services.GetRequiredService<IActiveExecutionRegistry>();
        _time = time ?? TimeProvider.System;
    }

    public ValueTask<Operation> GetAsync(string operation, CancellationToken ct = default) {
        return GetCoreAsync(operation, _services, ct);
    }

    private async ValueTask<Operation> GetCoreAsync(string operation, IServiceProvider source, CancellationToken ct) {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        var context = await MessageContexts.CaptureAsync(source, ct);
        return await _runner.RunAsync(context, async (services, token) => {
            var executions = services.GetRequiredService<IJobExecutionStore<TJob, TExecution>>();
            var execution = await FindAsync(executions, operation, token);
            return OperationMapper.FromExecution(execution);
        }, ct);
    }

    public ValueTask<Operation> WaitAsync(string operation, CancellationToken ct = default) {
        return WaitCoreAsync(operation, _services, ct);
    }

    public ValueTask<Operation> WaitAsync(string operation, AdviceContext parent, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(parent);
        return WaitCoreAsync(operation, parent.ServiceProvider, ct);
    }

    private async ValueTask<Operation> WaitCoreAsync(string operation, IServiceProvider source, CancellationToken ct) {
        while (true) {
            ct.ThrowIfCancellationRequested();
            var current = await GetCoreAsync(operation, source, ct);
            if (current.Done) return current;
            await Task.Delay(PollInterval, _time, ct);
        }
    }

    public ValueTask<Operation> CancelAsync(string operation, CancellationToken ct = default) {
        return CancelCoreAsync(operation, _services, ct);
    }

    public ValueTask<Operation> CancelAsync(string operation, AdviceContext parent, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(parent);
        return CancelCoreAsync(operation, parent.ServiceProvider, ct);
    }

    private async ValueTask<Operation> CancelCoreAsync(string operation, IServiceProvider source, CancellationToken ct) {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        var context = await MessageContexts.CaptureAsync(source, ct);
        var execution = await _runner.RunAsync(context, async (services, token) =>
            await FindAsync(services.GetRequiredService<IJobExecutionStore<TJob, TExecution>>(), operation, token), ct);
        if (execution.State.IsTerminal()) {
            throw new FailedPreconditionException(SchedulingResources.OPERATION_ALREADY_FINISHED,
                new Dictionary<string, string?> { ["name"] = execution.CanonicalName });
        }
        context = new MessageContext(execution.MessageContext ?? new());
        for (var attempt = 0; attempt < 2; attempt++) {
            var result = await _runner.RunAsync<Operation?>(context, async (services, token) => {
                var store = services.GetRequiredService<IJobExecutionStore<TJob, TExecution>>();
                if (attempt != 0) {
                    execution = await FindAsync(store, operation, token);
                    if (execution.State.IsTerminal()) return OperationMapper.FromExecution(execution);
                }
                if (await JobSettlement<TJob, TExecution>.CancelAsync(services, store, execution,
                    _time.GetUtcNow().UtcDateTime, () => _executions.Cancel(execution.Uid.ToString("n")), token)) {
                    return OperationMapper.FromExecution(execution);
                }
                return null;
            }, ct);
            if (result is not null) return result;
        }
        var winner = await GetCoreAsync(operation, source, ct);
        if (winner.Done) return winner;
        throw new AbortedException("Operation cancellation lost its concurrent transition.");
    }

    public async ValueTask<Operation> ExecuteAsync(
        string method,
        Func<Operation, CancellationToken, ValueTask<string?>> execute,
        CancellationToken ct = default
    ) {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(execute);

        var duration = _options.Value.ExecutionLease;
        if (duration <= TimeSpan.Zero) throw new InvalidOperationException("Execution lease must be greater than zero.");
        var context = await MessageContexts.CaptureAsync(_services, ct);
        var execution = new TExecution {
            MessageContext = new(context.Items),
            Method = method,
            State = ExecutionState.Running,
            StartTime = _time.GetUtcNow().UtcDateTime,
            LeaseExpireTime = _time.GetUtcNow().UtcDateTime.Add(duration),
        };
        JobExecutionLease<TJob, TExecution>? lease = null;
        try {
            await _runner.RunAsync(context, (services, token) => {
                var store = services.GetRequiredService<IJobExecutionStore<TJob, TExecution>>();
                return CreateLeaseAsync(store, token);
            }, ct);
        } catch (Exception creationFailure) {
            if (lease is null) throw;
            try {
                await lease.DisposeAsync();
            } catch (Exception cleanup) {
                throw new AggregateException(creationFailure, cleanup);
            }
            throw;
        }

        await using var owned = lease ?? throw new InvalidOperationException("Inline execution lease was not created.");
        var state = ExecutionState.Succeeded;
        string? output;
        string? error = null;
        try {
            owned.ThrowIfOwnershipLost();
            output = await _runner.RunAsync(context, async (_, token) => {
                owned.ThrowIfOwnershipLost();
                await owned.ConfirmAsync(token);
                owned.ThrowIfOwnershipLost();
                var result = await execute(OperationMapper.FromExecution(execution), token);
                owned.ThrowIfOwnershipLost();
                return result;
            }, owned.Token);
        } catch (OperationCanceledException) when (owned.Token.IsCancellationRequested) {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await owned.TransitionAsync(store => {
                execution.State = ExecutionState.Cancelled;
                execution.EndTime = _time.GetUtcNow().UtcDateTime;
                return store.TrySettleAsync(execution, cleanup.Token);
            }, cleanup.Token);
            throw;
        } catch (Exception) when (owned.Token.IsCancellationRequested) {
            throw;
        } catch (Exception exception) {
            state = ExecutionState.Failed;
            error = exception.Message;
            output = null;
        }
        using var completion = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        if (!await owned.TransitionAsync(store => {
            execution.State = state;
            execution.Output = output;
            execution.RecentError = error;
            execution.EndTime = _time.GetUtcNow().UtcDateTime;
            return store.TrySettleAsync(execution, completion.Token);
        }, completion.Token)) {
            var canonical = execution.CanonicalName
                         ?? throw new InvalidOperationException("Inline execution has no canonical name.");
            var winner = await GetAsync(canonical, completion.Token);
            if (winner.Done) return winner;
            throw new AbortedException("Inline operation lost its terminal transition.");
        }
        return OperationMapper.FromExecution(execution);

        async ValueTask<bool> CreateLeaseAsync(IJobExecutionStore<TJob, TExecution> store, CancellationToken token) {
            if (await store.CreateAsync(execution, token) != MutationResult.Applied) {
                throw new InvalidOperationException("Inline execution creation was not applied.");
            }
            lease = new JobExecutionLease<TJob, TExecution>(
                _runner, context, execution, duration, _time, _executions, token);
            return true;
        }
    }

    private TimeSpan PollInterval {
        get {
            var interval = _options.Value.OperationPollInterval;
            return interval > TimeSpan.Zero
                ? interval
                : throw new InvalidOperationException("Operation poll interval must be greater than zero.");
        }
    }

    private static async ValueTask<TExecution> FindAsync(
        IJobExecutionStore<TJob, TExecution> executions,
        string operation,
        CancellationToken ct
    ) {
        var execution = await executions.FindAsync(operation, ct);

        return execution ?? throw new NotFoundException(
            SchedulingResources.OPERATION_NOT_FOUND,
            new Dictionary<string, string?> { ["name"] = operation });
    }
}
