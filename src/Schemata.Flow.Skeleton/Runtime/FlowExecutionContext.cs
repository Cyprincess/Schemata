using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;

namespace Schemata.Flow.Skeleton.Runtime;

/// <summary>
///     Transactional services supplied by the Flow handler to a runtime engine invocation.
/// </summary>
public sealed class FlowExecutionContext
{
    /// <summary>Initializes a flow execution context.</summary>
    /// <param name="unitOfWork">The unit of work shared by process, token, transition, source, and user repositories.</param>
    /// <param name="services">The scoped service provider used to resolve repositories and advisors.</param>
    public FlowExecutionContext(IUnitOfWork unitOfWork, IServiceProvider services) {
        UnitOfWork = unitOfWork;
        Services   = services;
    }

    /// <summary>The unit of work shared by every repository enlisted during this engine call.</summary>
    public IUnitOfWork UnitOfWork { get; }

    /// <summary>The scoped service provider used to resolve repositories and advisors.</summary>
    public IServiceProvider Services { get; }

    /// <summary>Stages a process through the joined repository before its name is referenced.</summary>
    public required Func<SchemataProcess, CancellationToken, Task> CreateProcessAsync { get; init; }

    /// <summary>Stages a token through the joined repository before its name is referenced.</summary>
    public required Func<SchemataProcessToken, CancellationToken, Task> CreateTokenAsync { get; init; }

    /// <summary>Persists a called process snapshot within the current unit of work.</summary>
    public required Func<ProcessSnapshot, CancellationToken, Task> PersistSnapshotAsync { get; init; }

    /// <summary>
    ///     The principal that initiated this engine operation, or <see langword="null" /> for
    ///     system-initiated continuations (timer and event bridges).
    /// </summary>
    public ClaimsPrincipal? Principal { get; init; }

    /// <summary>Resolves persisted and staged tokens from the Flow persistence owner's index.</summary>
    public Func<string, string, CancellationToken, ValueTask<SchemataProcessToken?>>? FindTokenAsync { get; init; }

    /// <summary>Reads bindings staged by the shared Flow persistence owner before database publication.</summary>
    public Func<string, string?, string, SchemataProcessSource?>? FindSourceBinding { get; init; }

    /// <summary>Reads a persisted binding through the host-selected binding entity type.</summary>
    public Func<string, string?, string, CancellationToken, ValueTask<SchemataProcessSource?>>? FindPersistedSourceAsync { get; init; }

    /// <summary>Creates an unpersisted binding row of the host-selected binding entity type.</summary>
    public Func<string, string?, string, SchemataProcessSource>? NewSourceBinding { get; init; }

    /// <summary>Lists persisted binding rows of the host-selected binding entity type by process, source canonical name, and source type.</summary>
    public Func<string, string, string, CancellationToken, IAsyncEnumerable<SchemataProcessSource>>? ListSourceBindingsAsync { get; init; }

    /// <summary>Stages a new binding row through the host-selected binding entity type.</summary>
    public Func<SchemataProcessSource, CancellationToken, ValueTask<MutationResult>>? CreateSourceBindingAsync { get; init; }

    /// <summary>Updates a binding row through the host-selected binding entity type.</summary>
    public Func<SchemataProcessSource, CancellationToken, ValueTask<MutationResult>>? UpdateSourceBindingAsync { get; init; }

    /// <summary>Retains an applied binding mutation in the shared Flow persistence scope.</summary>
    public Action<SchemataProcessSource>? TrackSourceBinding { get; init; }

    /// <summary>Checks persisted binding expectations before the operation mutates a loaded source.</summary>
    public Func<string, Type, string, Guid, CancellationToken, ValueTask>? ValidateSourceAsync { get; init; }

    /// <summary>Compensation handlers restored from persisted process state for this engine operation.</summary>
    public IReadOnlyList<ProcessCompensationBinding> LoadedCompensationBindings { get; init; } = [];

    /// <summary>
    ///     Unknown-outcome request identifiers owned by the enclosing Flow persistence scope, shared
    ///     with called subprocesses that participate in the same unit of work.
    /// </summary>
    public FlowEffectWriteSet? EffectWrites { get; init; }

    private FlowTriggerConditionNotMetException? _triggerRefusal;

    /// <summary>Creates the refusal for the current catch after its transition guards evaluate to false.</summary>
    public FlowTriggerConditionNotMetException RefuseTrigger(string trigger, string? state) {
        return _triggerRefusal = new FlowTriggerConditionNotMetException(trigger, state);
    }

    internal bool TakeTriggerRefusal(FlowTriggerConditionNotMetException error) {
        if (!ReferenceEquals(_triggerRefusal, error)) {
            return false;
        }

        _triggerRefusal = null;
        return true;
    }

    internal List<ProcessCompensationBinding> CompensationBindings { get; } = [];

    internal bool CompensationBindingsLoaded { get; set; }
    /// <summary>Transitions recorded by nested entry owners during target resolution; the engine appends them to the snapshot it returns.</summary>
    internal List<SchemataProcessTransition> DeferredTransitions { get; } = [];


    internal IDictionary<(Type SourceType, string CanonicalName), object> TouchedSources { get; init; } = new Dictionary<(Type SourceType, string CanonicalName), object>();

    internal IDictionary<(Type SourceType, string CanonicalName), Guid> InitialSourceStamps { get; init; } = new Dictionary<(Type SourceType, string CanonicalName), Guid>();

    internal async ValueTask TrackSourceStampAsync(string process, Type type, string canonical, Guid current, CancellationToken ct) {
        var key = (type, canonical);
        var initial = InitialSourceStamps.TryGetValue(key, out var stamp) ? stamp : current;
        if (ValidateSourceAsync is { } validate) {
            await validate(process, type, canonical, initial, ct);
        }
        InitialSourceStamps.TryAdd(key, initial);
    }
}
