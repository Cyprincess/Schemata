using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Event.Skeleton;
using Schemata.Flow.Event.Events;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Runtime;

namespace Schemata.Flow.Event.Runtime;

/// <summary>Publishes process lifecycle notifications to the event bus.</summary>
public sealed class ProcessEventLifecycleObserver : IProcessLifecycleObserver
{
    private readonly IServiceProvider _services;

    /// <summary>Creates an observer that resolves the event bus from the active scope.</summary>
    public ProcessEventLifecycleObserver(IServiceProvider services) {
        _services = services;
    }

    #region IProcessLifecycleObserver Members

    public async Task OnStartedAsync(SchemataProcess process, CancellationToken ct = default) {
        await PublishAsync(new ProcessStartedEvent {
            ProcessCanonicalName = process.CanonicalName ?? string.Empty,
            DefinitionName       = process.DefinitionName,
            DefinitionVersion    = process.DefinitionVersion,
        }, process, ct);
    }

    public async Task OnTransitionedAsync(
        SchemataProcess           process,
        SchemataProcessTransition transition,
        CancellationToken         ct = default
    ) {
        await PublishAsync(new TransitionMadeEvent {
            ProcessCanonicalName = process.CanonicalName ?? string.Empty,
            FromStateName        = transition.Previous,
            ToStateName          = transition.Posterior,
        }, process, ct);
    }

    public async Task OnTerminatedAsync(SchemataProcess process, CancellationToken ct = default) {
        await PublishAsync(new ProcessCompletedEvent {
            ProcessCanonicalName = process.CanonicalName ?? string.Empty,
            DefinitionName       = process.DefinitionName,
            DefinitionVersion    = process.DefinitionVersion,
        }, process, ct);
    }

    public async Task OnFailedAsync(SchemataProcess process, Exception exception, CancellationToken ct = default) {
        await PublishAsync(new ProcessFailedEvent {
            ProcessCanonicalName = process.CanonicalName ?? string.Empty,
            DefinitionName       = process.DefinitionName,
            DefinitionVersion    = process.DefinitionVersion,
            ErrorMessage         = exception.Message,
        }, process, ct);
    }

    #endregion

    private async Task PublishAsync<TEvent>(TEvent @event, SchemataProcess process, CancellationToken ct)
        where TEvent : IEvent {
        var bus = _services.GetRequiredService<IEventBus>();
        await bus.PublishAsync(@event, process, ct);
    }

}
