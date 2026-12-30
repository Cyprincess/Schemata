using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Advice;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Common.Errors;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;

namespace Schemata.Flow.Foundation.Handlers;

/// <summary>
///     Runtime support shared by the resource-method handlers: process loading, joined persistence,
///     engine resolution, advisor and catch pipelines, and source-binding writes. Entity access is
///     closed on the types the host registered through <c>UseFlow</c>.
/// </summary>
/// <typeparam name="TProcess">The persisted process entity type registered by the host.</typeparam>
/// <typeparam name="TToken">The persisted token entity type registered by the host.</typeparam>
/// <typeparam name="TTransition">The persisted transition entity type registered by the host.</typeparam>
/// <typeparam name="TCompensation">The persisted compensation entity type registered by the host.</typeparam>
/// <typeparam name="TParticipant">The persisted participant entity type registered by the host.</typeparam>
/// <typeparam name="TSource">The persisted source-binding entity type registered by the host.</typeparam>
internal sealed class FlowHandlerSupport<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>(
    IProcessRegistry                               registry,
    ProcessPersistence<TProcess, TToken, TTransition, TCompensation, TSource> persistence,
    ProcessLifecycleNotifier                       notifier,
    IServiceProvider                               services,
    IOptions<SchemataFlowOptions>                  options
)
    where TProcess : SchemataProcess, new()
    where TToken : SchemataProcessToken, new()
    where TTransition : SchemataProcessTransition, new()
    where TCompensation : SchemataProcessCompensation, new()
    where TParticipant : SchemataProcessParticipant, new()
    where TSource : SchemataProcessSource, new()
{
    private static readonly ConcurrentDictionary<Type, ISourceWorker?> SourceWorkers;

    static FlowHandlerSupport() {
        SourceWorkers = new();
        FlowLocalization.EnsureRegistered();
    }

    internal ProcessPersistence<TProcess, TToken, TTransition, TCompensation, TSource> Persistence => persistence;

    internal ProcessLifecycleNotifier Notifier => notifier;
    internal FlowAccessPolicy<TProcess, TToken, TParticipant>? Access => services.GetService<FlowAccessPolicy<TProcess, TToken, TParticipant>>();

    internal IServiceProvider Services => services;

    internal int SignalBroadcastConcurrency => Math.Max(1, options.Value.SignalBroadcastConcurrency);

    internal async ValueTask<TProcess> LoadProcessAsync(string canonicalName, CancellationToken ct) {
        var process = await persistence.FindAsync(services, canonicalName, ct);
        if (process is null) {
            throw new NotFoundException(
                FlowResources.PROCESS_NOT_REGISTERED,
                new Dictionary<string, string?> { ["name"] = canonicalName }
            );
        }

        return process;
    }

    internal ProcessRegistration ResolveRegistration(string definitionName, string version) {
        if (string.IsNullOrWhiteSpace(version)) throw new InvalidArgumentException(FlowResources.FLOW_DEFINITION_VERSION_REQUIRED);
        var registration = registry.GetRegistration(definitionName, version);
        if (registration is null) {
            throw new NotFoundException(
                FlowResources.PROCESS_NOT_REGISTERED,
                new Dictionary<string, string?> { ["name"] = definitionName }
            );
        }

        return registration;
    }

    internal ProcessRegistration ResolveRegistration(SchemataProcess process) {
        if (string.IsNullOrWhiteSpace(process.DefinitionVersion) || process.DefinitionVersion == "latest") {
            throw new FailedPreconditionException(FlowResources.FLOW_DEFINITION_VERSION_UNBOUND);
        }
        return registry.GetRegistration(process.DefinitionName, process.DefinitionVersion)
            ?? throw new FailedPreconditionException(FlowResources.FLOW_DEFINITION_VERSION_NOT_REGISTERED,
                new Dictionary<string, string?> { ["name"] = process.DefinitionName, ["version"] = process.DefinitionVersion });
    }

    internal IFlowRuntime<TProcess, TToken, TTransition> ResolveEngine(ProcessRegistration registration) {
        var engine = services.GetKeyedService<IFlowRuntime<TProcess, TToken, TTransition>>(registration.Engine);
        if (engine is null) {
            throw new FailedPreconditionException(
                FlowResources.FLOW_RUNTIME_NOT_REGISTERED,
                new Dictionary<string, string?> { ["engine"] = registration.Engine }
            );
        }

        return engine;
    }

    internal ValueTask ExecuteWithNotificationAsync(
        SchemataProcess                                                                                 process,
        Func<FlowPersistenceScope<TProcess, TToken, TTransition, TCompensation, TSource>, CancellationToken, Task> action,
        CancellationToken                                                                              ct,
        Func<FlowTriggerConditionNotMetException, bool>?                                                isCurrentRefusal = null
    ) => ExecuteWithNotificationAsync(() => process, action, ct, isCurrentRefusal);

    internal async ValueTask ExecuteWithNotificationAsync(
        Func<SchemataProcess?>                                                                          getProcess,
        Func<FlowPersistenceScope<TProcess, TToken, TTransition, TCompensation, TSource>, CancellationToken, Task> action,
        CancellationToken                                                                              ct,
        Func<FlowTriggerConditionNotMetException, bool>?                                                isCurrentRefusal = null
    ) {
        try {
            await persistence.ExecuteAsync(services, action, ct);
        } catch (FlowTriggerConditionNotMetException ex) when (isCurrentRefusal?.Invoke(ex) == true) {
            throw;
        } catch (Exception ex) {
            if (getProcess() is { } process) {
                try {
                    await notifier.NotifyFailedAsync(process, ex, ct);
                } catch {
                    // Failure notifications must never mask the primary persistence or settlement error.
                }
            }

            if (ex is FlowTriggerConditionNotMetException) {
                throw new InvalidOperationException("A nested Flow trigger was refused during execution.", ex);
            }

            throw;
        }
    }

    internal ValueTask<ProcessSnapshot> TriggerAddressedAsync(
        TProcess                                            process,
        ProcessRegistration                                 registration,
        IFlowRuntime<TProcess, TToken, TTransition>         engine,
        IEventDefinition                                    trigger,
        object?                                             payload,
        string?                                             token,
        bool                                                resolveTarget,
        ClaimsPrincipal?                                    principal,
        AdviceContext                                       advice,
        CancellationToken                                   ct
    ) => TriggerAddressedCoreAsync(
        process,
        registration,
        engine,
        process.CanonicalName ?? throw new InvalidOperationException("Process canonical name is required."),
        trigger,
        payload,
        token,
        resolveTarget,
        principal,
        advice,
        ct);

    internal ValueTask<ProcessSnapshot> TriggerTimerAsync(
        RunTimerRequest   timerRequest,
        AdviceContext     advice,
        CancellationToken ct
    ) => TriggerAddressedCoreAsync(
        initialProcess: null,
        initialRegistration: null,
        initialEngine: null,
        timerRequest.ProcessCanonicalName,
        timerRequest.Trigger,
        payload: null,
        timerRequest.Token,
        resolveTarget: false,
        principal: null,
        advice,
        ct,
        timerRequest);

    private async ValueTask<ProcessSnapshot> TriggerAddressedCoreAsync(
        TProcess?                                           initialProcess,
        ProcessRegistration?                                initialRegistration,
        IFlowRuntime<TProcess, TToken, TTransition>?        initialEngine,
        string                                              processName,
        IEventDefinition                                    trigger,
        object?                                             payload,
        string?                                             token,
        bool                                                resolveTarget,
        ClaimsPrincipal?                                    principal,
        AdviceContext                                       advice,
        CancellationToken                                   ct,
        RunTimerRequest?                                    timerRequest = null
    ) {
        ProcessSnapshot? snapshot = null;
        FlowTriggerConditionNotMetException? refusal = null;
        SchemataProcess? notifyProcess = initialProcess;
        var advanced = true;

        try {
            await ExecuteWithNotificationAsync(() => notifyProcess, ExecuteAsync, ct, ex => ReferenceEquals(refusal, ex));
        } catch (FlowTriggerConditionNotMetException) when (timerRequest is not null) {
            ct.ThrowIfCancellationRequested();
        }

        if (snapshot is null) {
            throw new InvalidOperationException("The trigger did not produce a process snapshot.");
        }

        if (advanced) {
            await NotifyTransitionResultAsync(snapshot, ct);
        }

        return snapshot;

        async Task ExecuteAsync(FlowPersistenceScope<TProcess, TToken, TTransition, TCompensation, TSource> scope, CancellationToken current) {
            TProcess activeProcess;
            ProcessRegistration registration;
            IFlowRuntime<TProcess, TToken, TTransition> engine;
            if (timerRequest is not null) {
                var reloaded = await scope.Processes.FirstOrDefaultAsync(
                    q => q.Where(p => p.CanonicalName == processName),
                    current,
                    new QueryOptions(IgnoreOwner: true, IgnoreCache: true));
                if (reloaded is null || ProcessStates.IsTerminal(reloaded.State)) {
                    throw StaleTimer(timerRequest);
                }

                activeProcess = reloaded;
                notifyProcess = reloaded;
                registration = ResolveRegistration(reloaded);
                engine = ResolveEngine(registration);
            } else {
                if (initialProcess is null || initialRegistration is null || initialEngine is null) {
                    throw new InvalidOperationException("Flow trigger execution requires an active process and registration.");
                }

                activeProcess = initialProcess;
                registration = initialRegistration;
                engine = initialEngine;
            }

            var tokens    = await LoadTokensAsync(scope, processName, current, ignoreCache: timerRequest is not null);
            var context   = await CreateExecutionContextAsync(scope, activeProcess, principal, advice, current);
            var matches = await engine.FindTriggerTargetsAsync(
                registration.Definition, activeProcess, tokens, context, trigger, current);
            var selected = SelectTargets(matches, token, timerRequest?.Element, allowFanOut: trigger is Signal);
            var tokenName = selected.Count == 0 ? token : selected[0].TokenName;
            if (Access is { } access && principal is not null) {
                // Participant eligibility judges callers only; caller-free continuations are
                // admitted by the engine's live-token and generation checks below.
                if (tokenName is null) {
                    var live = tokens.Where(candidate => candidate.State is { } state && TokenStates.Live.Contains(state)).ToArray();
                    if (live.Length == 1) tokenName = live[0].CanonicalName;
                }
                var targets = tokens.Where(candidate => candidate.CanonicalName == tokenName).ToArray();
                await access.RequireEligibilityAsync(resolveTarget ? FlowConstants.Operations.Correlate : FlowConstants.Operations.RunEvent,
                    activeProcess, targets, principal, scope.UnitOfWork, current);
            }
            if (timerRequest is not null) {
                if (selected.Count != 1 || selected[0].Definition is not TimerDefinition expected
                 || !FlowEventMatcher.Matches(expected, timerRequest.Trigger)
                 || !tokens.Any(candidate => candidate.CanonicalName == selected[0].TokenName
                                         && candidate.Process == timerRequest.ProcessCanonicalName
                                         && candidate.State is "Active" or "Waiting")) {
                    throw StaleTimer(timerRequest);
                }

                await services.GetRequiredService<IFlowRunTimerValidator>()
                    .ValidateAsync(timerRequest, scope.UnitOfWork, current);

                var recorded = await scope.Transitions.ListAsync<TTransition>(
                    q => q.Where(t => t.Process == processName && t.TimerExecutionUid == timerRequest.ExecutionUid),
                    current,
                    new QueryOptions(IgnoreOwner: true, IgnoreCache: true)).ToListAsync(current);
                if (recorded.Any(t => t.Token == timerRequest.Token
                                   || tokens.Any(tok => tok.CanonicalName == t.Token && tok.Spawner == timerRequest.Token))) {
                    KeepWaiting();
                    return;
                }
            }

            if (selected.Count == 0) {
                throw new FailedPreconditionException(
                    FlowResources.PROCESS_TOKEN_NOT_READY,
                    new Dictionary<string, string?> { ["name"] = token });
            }

            var deliveries = BindPayloads(selected, trigger, payload, rawString: resolveTarget);
            var before = WaitingMap(tokens);
            try {
                snapshot = await engine.TriggerAsync(
                    registration.Definition, activeProcess, tokens, context, trigger, deliveries, current);
            } catch (FlowTriggerConditionNotMetException ex) when (context.TakeTriggerRefusal(ex)) {
                refusal = ex;
                if (timerRequest is not null) {
                    KeepWaiting();
                }

                throw;
            }
            if (timerRequest is not null) {
                if (snapshot.Transitions.Count == 0) {
                    advanced = false;
                    return;
                }

                var marked = snapshot.Transitions.FirstOrDefault(t =>
                    t.Process == processName
                    && (t.Token == timerRequest.Token
                     || snapshot.Tokens.Any(tok => tok.CanonicalName == t.Token && tok.Spawner == timerRequest.Token)));
                if (marked is null) {
                    throw StaleTimer(timerRequest);
                }

                marked.TimerExecutionUid = timerRequest.ExecutionUid;
            }

            EnsureCatchesHaveHandlers(registration.Definition, snapshot);
            await RunAdvisorsAsync(registration, scope, context, snapshot, before, advice, current);
            await persistence.PersistSnapshotAsync(scope, snapshot, current);
            if (Access is { } history) await history.RecordParticipationAsync(activeProcess, principal, scope.UnitOfWork, current);

            void KeepWaiting() {
                snapshot = new ProcessSnapshot { Process = activeProcess, Tokens = tokens, Transitions = [] };
                advanced = false;
            }
        }
    }

    internal async ValueTask<SignalDeliveryStatus> DeliverCohortsAsync(
        FlowPersistenceScope<TProcess, TToken, TTransition, TCompensation, TSource> scope,
        ProcessRegistration                                                        registration,
        IFlowRuntime<TProcess, TToken, TTransition>                                 engine,
        TProcess                                                                   process,
        IReadOnlyList<TToken>                                                      tokens,
        FlowExecutionContext                                                       context,
        IEventDefinition                                                           trigger,
        IReadOnlyList<FlowTriggerTarget>                                            targets,
        object?                                                                    payload,
        ClaimsPrincipal?                                                           principal,
        AdviceContext                                                              advice,
        List<ProcessSnapshot>                                                      committed,
        CancellationToken                                                          ct
    ) {
        var cohorts = targets.GroupBy(target => target.TokenName)
                             .Select(group => BindPayloads(group.ToArray(), trigger, payload, rawString: true))
                             .ToArray();
        var noDeliveryStatus = SignalDeliveryStatus.NoLongerWaiting;
        HashSet<FlowTriggerTarget>? live = null;
        var refresh = false;
        foreach (var cohort in cohorts) {
            if (refresh) {
                live = (await engine.FindTriggerTargetsAsync(registration.Definition, process, tokens, context, trigger, ct)).ToHashSet();
                refresh = false;
            }

            var candidates = cohort;
            if (live is { } eligible && !Array.TrueForAll(cohort, delivery => eligible.Contains(delivery.Target))) {
                candidates = Array.FindAll(cohort, delivery => eligible.Contains(delivery.Target));
                if (candidates.Length == 0) continue;
            }

            var snapshot = await TryTriggerAndPersistInScopeAsync(
                scope, registration, engine, process, tokens, context, trigger, candidates, principal, advice, ct);
            if (snapshot is null) {
                noDeliveryStatus = SignalDeliveryStatus.ConditionNotMet;
                continue;
            }

            committed.Add(snapshot);
            tokens = snapshot.Tokens as IReadOnlyList<TToken> ?? snapshot.Tokens.OfType<TToken>().ToList();
            refresh = true;
        }

        return noDeliveryStatus;
    }

    private async ValueTask<ProcessSnapshot?> TryTriggerAndPersistInScopeAsync(
        FlowPersistenceScope<TProcess, TToken, TTransition, TCompensation, TSource> scope,
        ProcessRegistration                                                         registration,
        IFlowRuntime<TProcess, TToken, TTransition>                                 engine,
        TProcess                                                                    process,
        IReadOnlyList<TToken>                                                       tokens,
        FlowExecutionContext                                                        context,
        IEventDefinition                                                            trigger,
        IReadOnlyList<(FlowTriggerTarget Target, object? Payload)>                  deliveries,
        ClaimsPrincipal?                                                            principal,
        AdviceContext                                                               advice,
        CancellationToken                                                           ct
    ) {
        var before = WaitingMap(tokens);
        ProcessSnapshot snapshot;
        try {
            snapshot = await engine.TriggerAsync(
                registration.Definition, process, tokens, context, trigger, deliveries, ct);
        } catch (FlowTriggerConditionNotMetException ex) when (context.TakeTriggerRefusal(ex)) {
            ct.ThrowIfCancellationRequested();
            return null;
        }

        EnsureCatchesHaveHandlers(registration.Definition, snapshot);
        await RunAdvisorsAsync(registration, scope, context, snapshot, before, advice, ct);
        await persistence.PersistSnapshotAsync(scope, snapshot, ct);
        if (Access is { } history) {
            await history.RecordParticipationAsync(process, principal, scope.UnitOfWork, ct);
        }

        return snapshot;
    }

    private (FlowTriggerTarget Target, object? Payload)[] BindPayloads(
        IReadOnlyList<FlowTriggerTarget> targets, IEventDefinition trigger, object? payload, bool rawString
    ) => FlowPayload.Bind(targets, trigger, payload, services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value, rawString);

    internal static FailedPreconditionException StaleTimer(RunTimerRequest request) => new(
        FlowResources.FLOW_TIMER_STALE_FIRING,
        new Dictionary<string, string?> { ["name"] = request.ProcessCanonicalName, ["element"] = request.Element });

    internal async Task RunAdvisorsAsync(
        ProcessRegistration                                                 registration,
        FlowPersistenceScope<TProcess, TToken, TTransition, TCompensation, TSource> scope,
        FlowExecutionContext                                                execution,
        ProcessSnapshot                                                     snapshot,
        IReadOnlyDictionary<string, string?>                                before,
        AdviceContext                                                       advice,
        CancellationToken                                                   ct
    ) {
        await RunSnapshotAdvisorsAsync(registration, scope, execution, snapshot, before, true, advice, ct);
    }

    internal async Task RunCalledSnapshotAdvisorsAsync(
        ProcessRegistration                                                 registration,
        FlowPersistenceScope<TProcess, TToken, TTransition, TCompensation, TSource> scope,
        FlowExecutionContext                                                execution,
        ProcessSnapshot                                                     snapshot,
        AdviceContext                                                       advice,
        CancellationToken                                                   ct
    ) {
        // The called snapshot runs inside the caller's transition: its sources flush once with the
        // outer snapshot, so this run advises without flushing the shared touched-source set.
        await RunSnapshotAdvisorsAsync(registration, scope, execution, snapshot, new Dictionary<string, string?>(), false, advice, ct);
    }

    private async Task RunSnapshotAdvisorsAsync(
        ProcessRegistration                                                 registration,
        FlowPersistenceScope<TProcess, TToken, TTransition, TCompensation, TSource> scope,
        FlowExecutionContext                                                execution,
        ProcessSnapshot                                                     snapshot,
        IReadOnlyDictionary<string, string?>                                before,
        bool                                                                flushSources,
        AdviceContext                                                       advice,
        CancellationToken                                                   ct
    ) {
        var tokens = snapshot.Transitions
                             .Select(transition => transition.Token)
                             .OfType<string>()
                             .Where(token => token.Length > 0)
                             .Distinct(StringComparer.Ordinal);
        foreach (var tokenCanonical in tokens) {
            var token = snapshot.Tokens.FirstOrDefault(current => current.CanonicalName == tokenCanonical);
            if (token is null) {
                continue;
            }

            var context = new FlowTransitionContext {
                Execution = execution,
                Definition            = registration.Definition,
                Snapshot              = snapshot,
                Token                 = TokenSnapshotFactory.From(token),
                PreviousWaitingAtName = before.TryGetValue(tokenCanonical, out var waiting) ? waiting : null,
                UnitOfWork            = scope.UnitOfWork,
                Principal             = execution.Principal,
            };
            await RunSourceAdvisorsAsync(registration, scope, execution, context, advice, ct);
        }

        if (flushSources) {
            await FlushTouchedSourcesAsync(scope, execution, snapshot.Process.CanonicalName ?? string.Empty, ct);
        }

        var handlers = services.GetServices<IFlowCatchHandler>().ToList();
        var arms = new Dictionary<string, FlowTransitionContext>(StringComparer.Ordinal);
        foreach (var transition in snapshot.Transitions) {
            if (transition.Token is not { Length: > 0 } tokenName) continue;

            var token = snapshot.Tokens.FirstOrDefault(current => current.CanonicalName == tokenName);
            if (token is null) {
                continue;
            }

            var context = new FlowTransitionContext {
                Execution = execution,
                Definition            = registration.Definition,
                Snapshot              = snapshot,
                Token                 = TokenSnapshotFactory.From(token),
                PreviousWaitingAtName = before.TryGetValue(tokenName, out var waiting) ? waiting : null,
                UnitOfWork = scope.UnitOfWork,
                Principal  = execution.Principal,
            };

            await Advisor.For<IFlowTransitionAdvisor>().RunAsync(advice, context, ct);
            arms[tokenName] = context;
        }

        foreach (var context in arms.Values) {
            foreach (var handler in handlers) {
                await handler.ArmAsync(context, ct);
            }
        }
    }

    internal void EnsureCatchesHaveHandlers(ProcessDefinition definition, ProcessSnapshot snapshot) {
        var handlers = services.GetServices<IFlowCatchHandler>().ToList();
        var changed = snapshot.Transitions
                              .Select(transition => transition.Token)
                              .OfType<string>()
                              .Where(token => token.Length > 0)
                              .Distinct(StringComparer.Ordinal);

        foreach (var tokenName in changed) {
            var token = snapshot.Tokens.FirstOrDefault(current => current.CanonicalName == tokenName);
            if (token is null) {
                continue;
            }

            foreach (var catchEvent in FlowResolver.ExternalCatches(definition, token)) {
                FlowCatchKind? kind = catchEvent.Definition switch {
                    Message         => FlowCatchKind.Message,
                    Signal          => FlowCatchKind.Signal,
                    TimerDefinition => FlowCatchKind.Timer,
                    _               => null,
                };

                if (kind is null || handlers.Any(handler => handler.Handles(kind.Value))) {
                    continue;
                }

                throw new FailedPreconditionException(
                    FlowResources.FLOW_CATCH_HANDLER_NOT_REGISTERED,
                    new Dictionary<string, string?> {
                        ["name"] = catchEvent.Name,
                        ["kind"] = kind.Value.ToString(),
                    });
            }
        }
    }

    internal async Task BindStartSourceAsync(
        FlowPersistenceScope<TProcess, TToken, TTransition, TCompensation, TSource> scope,
        ProcessRegistration                                                         registration,
        TProcess                                                                    process,
        object?                                                                     source,
        Type?                                                                       sourceType,
        string?                                                                     sourceName,
        CancellationToken                                                           ct
    ) {
        if (source is null && string.IsNullOrEmpty(sourceName)) {
            return;
        }

        var (name, type, canonical, stamp) = StartSource(registration, source, sourceType, sourceName);
        var binding = new TSource {
            Process = process.CanonicalName ?? throw new InvalidOperationException("Process canonical name is required."),
            Token = null, Name = name,
            SourceType = type, Source = canonical, SourceTimestamp = stamp,
        };
        if (stamp is not null) {
            var worker = SourceWorkers.GetOrAdd(registration.SourceTypes[name].SourceType, CreateSourceWorker)
                ?? throw new InvalidOperationException($"Source binding '{name}' requires a canonical-name entity type.");
            await worker.ValidateStartAsync(services, scope.UnitOfWork, binding, ct);
        }
        if (await scope.Mutation<TSource>().CreateAsync(binding, scope.UnitOfWork, ct) != MutationResult.Applied) {
            throw new FailedPreconditionException("Flow source binding was not applied.");
        }
        scope.TrackSourceBinding(binding);
    }

    internal static (string Name, string Type, string Canonical, Guid? Stamp) StartSource(
        ProcessRegistration registration,
        object?             source,
        Type?               sourceType,
        string?             sourceName
    ) {
        if (source is ICanonicalName canonicalSource) {
            if (canonicalSource.CanonicalName is null) {
                throw new FailedPreconditionException(
                    FlowResources.FLOW_PROCESS_SOURCE_NAME_REQUIRED,
                    new Dictionary<string, string?> {
                        ["name"]   = registration.Name,
                        ["source"] = canonicalSource.GetType().Name,
                    });
            }

            if (sourceType is null) {
                throw new FailedPreconditionException(
                    FlowResources.PROCESS_SOURCE_BINDING_AMBIGUOUS,
                    new Dictionary<string, string?> { ["type"] = null });
            }

            var candidates = registration.SourceTypes.Values
                                         .Where(descriptor => descriptor.SourceType == sourceType)
                                         .ToList();
            var conventional = FlowSourceDescriptor.DefaultBindingName(sourceType);
            var binding = candidates.FirstOrDefault(descriptor => descriptor.BindingName == conventional);
            if (binding is null) {
                if (candidates.Count != 1) {
                    throw new FailedPreconditionException(
                        FlowResources.PROCESS_SOURCE_BINDING_AMBIGUOUS,
                        new Dictionary<string, string?> { ["type"] = FlowSourceTypeNames.ToName(sourceType) });
                }

                binding = candidates[0];
            }

            return (
                binding.BindingName,
                FlowSourceTypeNames.ToName(sourceType),
                canonicalSource.CanonicalName,
                source is IConcurrency concurrency ? concurrency.Timestamp : null);
        }

        var types = registration.SourceTypes.ToList();
        if (types.Count != 1) {
            throw new FailedPreconditionException(
                FlowResources.FLOW_PROCESS_SOURCE_AMBIGUOUS,
                new Dictionary<string, string?> {
                    ["name"]  = registration.Name,
                    ["count"] = types.Count.ToString(),
                });
        }

        if (sourceName is null) {
            throw new FailedPreconditionException(
                FlowResources.FLOW_PROCESS_SOURCE_NAME_REQUIRED,
                new Dictionary<string, string?> {
                    ["name"]   = registration.Name,
                    ["source"] = types[0].Key,
                });
        }

        return (types[0].Key, FlowSourceTypeNames.ToName(types[0].Value.SourceType), sourceName, null);
    }

    internal static Dictionary<string, string?> WaitingMap(IEnumerable<SchemataProcessToken> tokens) {
        var waiting = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var token in tokens) {
            if (token.CanonicalName is { Length: > 0 } name) waiting.Add(name, token.WaitingAtName);
        }

        return waiting;
    }

    internal static TTransition CancelTransition(
        SchemataProcess      process,
        SchemataProcessToken token,
        string?              previous,
        string               posterior,
        string               @event,
        ClaimsPrincipal?     principal
    ) {
        if (process.CanonicalName is not { Length: > 0 } canonical) {
            throw new InvalidOperationException("Process canonical name is required before creating a transition.");
        }
        return new() {
            Process   = canonical,
            Token     = token.CanonicalName,
            Kind      = TransitionKind.Cancel,
            Previous  = previous,
            Posterior = posterior,
            Event     = @event,
            UpdatedBy = ResolveUpdatedBy(principal),
        };
    }

    internal static async ValueTask<IReadOnlyList<TToken>> LoadTokensAsync(
        FlowPersistenceScope<TProcess, TToken, TTransition, TCompensation, TSource> scope,
        string                                                                      processName,
        CancellationToken                                                           ct,
        bool                                                                        ignoreCache = false
    ) {
        var list = new List<TToken>();
        await foreach (var token in scope.Tokens.ListAsync<TToken>(
                           query => query.Where(current => current.Process == processName), ct,
                           new QueryOptions(IgnoreOwner: true, IgnoreCache: ignoreCache))) {
            list.Add(token);
        }
        scope.IndexTokens(processName, list);

        return list;
    }

    internal async ValueTask<FlowExecutionContext> CreateExecutionContextAsync(
        FlowPersistenceScope<TProcess, TToken, TTransition, TCompensation, TSource> scope,
        TProcess                                                                    process,
        ClaimsPrincipal?                                                            principal,
        AdviceContext                                                               advice,
        CancellationToken                                                           ct
    ) {
        var bindings = new List<ProcessCompensationBinding>();
        if (!string.IsNullOrEmpty(process.CanonicalName)) {
            await foreach (var binding in scope.Compensations.ListAsync<TCompensation>(
                               query => query.Where(row => row.Process == process.CanonicalName)
                                             .OrderBy(row => row.ScopeOwnerCanonicalName)
                                             .ThenBy(row => row.RegistrationOrder)
                                             .ThenBy(row => row.ActivityName), ct,
                               new QueryOptions(IgnoreOwner: true))) {
                bindings.Add(new(
                    binding.ScopeOwnerCanonicalName,
                    binding.ActivityName,
                    binding.BoundaryName,
                    binding.RegistrationOrder));
            }
        }

        FlowExecutionContext? context = null;
        context = new(scope.UnitOfWork, services) {
            LoadedCompensationBindings = bindings,
            EffectWrites               = scope.EffectWrites,
            Principal                  = principal,
            FindTokenAsync = async (processName, tokenName, token) => {
                var index = await scope.GetTokenIndexAsync(processName, token);
                return index.TryGetValue(tokenName, out var entity) ? entity : null;
            },
            FindSourceBinding = scope.FindSourceBinding,
            NewSourceBinding = (processName, tokenName, name) => new TSource {
                Process = processName, Token = tokenName, Name = name,
            },
            FindPersistedSourceAsync = async (processName, tokenName, name, token) => {
                return await scope.Sources.SingleOrDefaultAsync(
                    query => query.Where(binding => binding.Process == processName
                                                 && binding.Token == tokenName
                                                 && binding.Name == name), token,
                    new QueryOptions(IgnoreOwner: true));
            },
            ListSourceBindingsAsync = (processName, canonicalName, sourceTypeName, token) =>
                scope.Sources.ListAsync<TSource>(
                    query => query.Where(binding => binding.Process == processName
                                                 && binding.Source == canonicalName
                                                 && binding.SourceType == sourceTypeName), token,
                    new QueryOptions(IgnoreOwner: true)),
            CreateSourceBindingAsync = async (row, token) =>
                await scope.Mutation<TSource>().CreateAsync((TSource)row, scope.UnitOfWork, token),
            UpdateSourceBindingAsync = async (row, token) =>
                await scope.Mutation<TSource>().UpdateAsync((TSource)row, scope.UnitOfWork, ct: token),
            TrackSourceBinding = row => scope.TrackSourceBinding((TSource)row),
            ValidateSourceAsync = async (processName, sourceType, canonical, initial, token) => {
                var type = FlowSourceTypeNames.ToName(sourceType);
                await foreach (var row in scope.Sources.ListAsync<TSource>(
                                   query => query.Where(binding => (binding.Process == processName || binding.Process == process.CanonicalName)
                                                               && binding.SourceType == type
                                                               && binding.Source == canonical), token,
                                   new QueryOptions(IgnoreOwner: true))) {
                    if (scope.FindSourceBinding(row.Process, row.Token, row.Name)?.Uid == row.Uid) continue;
                    RequireSourceStamp(row, initial, canonical);
                }
            },
            CreateProcessAsync = (entity, token) => scope.CreateProcessAsync((TProcess)entity, token),
            CreateTokenAsync   = (entity, token) => scope.CreateTokenAsync((TToken)entity, token),
            PersistSnapshotAsync = (snapshot, token) => RouteCalledSnapshotAsync(scope,
                context ?? throw new InvalidOperationException("Flow execution has not started."), snapshot, advice, token),
        };

        return context;
    }

    private async Task RouteCalledSnapshotAsync(
        FlowPersistenceScope<TProcess, TToken, TTransition, TCompensation, TSource> scope,
        FlowExecutionContext                                                        execution,
        ProcessSnapshot                                                             snapshot,
        AdviceContext                                                               advice,
        CancellationToken                                                           ct
    ) {
        // A called child process snapshot flows through the same catch-handler, advisor, and
        // persistence owners as any other snapshot; its tokens had no prior waiting state.
        var registration = ResolveRegistration(snapshot.Process);
        EnsureCatchesHaveHandlers(registration.Definition, snapshot);
        await RunCalledSnapshotAdvisorsAsync(registration, scope, execution, snapshot, advice, ct);
        await persistence.PersistSnapshotAsync(scope, snapshot, ct);
    }

    internal static TProcess NewProcess(ProcessRegistration registration, StartProcessOptions? startOptions) {
        return new() {
            DefinitionName = registration.Name,
            DefinitionVersion = registration.Version,
            DisplayName    = string.IsNullOrWhiteSpace(startOptions?.DisplayName) ? null : startOptions.DisplayName,
            Description    = string.IsNullOrWhiteSpace(startOptions?.Description) ? null : startOptions.Description,
            IdempotencyKey = string.IsNullOrWhiteSpace(startOptions?.IdempotencyKey) ? null : startOptions.IdempotencyKey,
        };
    }

    internal async ValueTask NotifyTransitionResultAsync(ProcessSnapshot snapshot, CancellationToken ct) {
        await notifier.NotifyTransitionedAsync(snapshot, ct);
        if (ProcessStates.IsTerminal(snapshot.Process.State)) {
            await notifier.NotifyTerminatedAsync(snapshot.Process, ct);
        }
    }

    internal static string? ResolveUpdatedBy(ClaimsPrincipal? principal) {
        if (principal is null) {
            return null;
        }

        var subject = principal.FindFirst(SchemataConstants.IdentityClaims.Subject)?.Value;
        if (!string.IsNullOrWhiteSpace(subject)) {
            return $"users/{subject}";
        }

        return principal.Identity?.Name;
    }


    private async Task FlushTouchedSourcesAsync(
        FlowPersistenceScope<TProcess, TToken, TTransition, TCompensation, TSource> scope,
        FlowExecutionContext                                                        execution,
        string                                                                      process,
        CancellationToken                                                           ct
    ) {
        foreach (var ((sourceType, _), entity) in execution.TouchedSources) {
            var worker = SourceWorkers.GetOrAdd(sourceType, CreateSourceWorker);
            if (worker is not null) {
                await worker.FlushAsync(services, scope, execution, entity, process, ct);
            }
        }

        execution.TouchedSources.Clear();
    }

    private async Task RunSourceAdvisorsAsync(
        ProcessRegistration                                                         registration,
        FlowPersistenceScope<TProcess, TToken, TTransition, TCompensation, TSource> scope,
        FlowExecutionContext                                                        execution,
        FlowTransitionContext                                                       context,
        AdviceContext                                                               advice,
        CancellationToken                                                           ct
    ) {
        var process = context.Snapshot.Process.CanonicalName;
        if (string.IsNullOrEmpty(process)) {
            return;
        }

        var token    = context.Token.CanonicalName;
        var bindings = new List<TSource>();
        await foreach (var binding in scope.Sources.ListAsync<TSource>(
                           query => query.Where(source => source.Process == process
                                                      && (source.Token == null || source.Token == token)), ct,
                           new QueryOptions(IgnoreOwner: true))) {
            bindings.Add(binding);
        }
        foreach (var staged in scope.StagedSourceBindings) {
            if (staged.Process != process || (staged.Token is not null && staged.Token != token)) continue;
            var index = bindings.FindIndex(row => row.Uid == staged.Uid);
            if (index < 0) bindings.Add(staged);
            else bindings[index] = staged;
        }

        foreach (var binding in bindings) {
            if (!registration.SourceTypes.TryGetValue(binding.Name, out var descriptor)
             || FlowSourceTypeNames.ToName(descriptor.SourceType) != binding.SourceType) {
                continue;
            }

            var worker = SourceWorkers.GetOrAdd(descriptor.SourceType, CreateSourceWorker);
            if (worker is not null) {
                await worker.AdviseAsync(services, scope.UnitOfWork, execution, context, binding.Source, advice, ct);
            }
        }
    }

    private static IReadOnlyList<FlowTriggerTarget> SelectTargets(
        IReadOnlyList<FlowTriggerTarget> matches, string? token, string? element, bool allowFanOut
    ) {
        FlowTriggerTarget? first = null;
        List<FlowTriggerTarget>? group = null;
        foreach (var match in matches) {
            if ((!string.IsNullOrEmpty(token) && match.TokenName != token)
             || (element is not null && match.ElementName != element)) {
                continue;
            }

            if (first is null) {
                first = match;
            } else {
                if (!allowFanOut || match.TokenName != first.TokenName) return [];

                (group ??= [first]).Add(match);
            }
        }

        return group is not null ? group : first is not null ? [first] : [];
    }

    private static void RequireSourceStamp(SchemataProcessSource binding, Guid initial, string canonical) {
        if (binding.SourceTimestamp is { } expected && expected != initial) {
            throw new FailedPreconditionException(
                FlowResources.FLOW_SOURCE_MODIFIED_CONCURRENTLY,
                new Dictionary<string, string?> { ["name"] = canonical });
        }
    }

    private static ISourceWorker? CreateSourceWorker(Type type) {
        if (!typeof(ICanonicalName).IsAssignableFrom(type)) {
            return null;
        }

        var create = typeof(FlowHandlerSupport<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>)
            .GetMethod(nameof(CreateSourceWorkerCore), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            ?? throw new MissingMethodException(nameof(CreateSourceWorkerCore));
        return (ISourceWorker?)create.MakeGenericMethod(type).Invoke(null, null);
    }

    private static ISourceWorker CreateSourceWorkerCore<TSourceEntity>()
        where TSourceEntity : class, ICanonicalName {
        return new SourceWorker<TSourceEntity>();
    }

    private interface ISourceWorker
    {
        Task ValidateStartAsync(
            IServiceProvider provider,
            IUnitOfWork unitOfWork,
            SchemataProcessSource binding,
            CancellationToken ct
        );

        Task AdviseAsync(
            IServiceProvider      provider,
            IUnitOfWork           unitOfWork,
            FlowExecutionContext  execution,
            FlowTransitionContext context,
            string                source,
            AdviceContext         advice,
            CancellationToken     ct
        );

        Task FlushAsync(
            IServiceProvider                                                            provider,
            FlowPersistenceScope<TProcess, TToken, TTransition, TCompensation, TSource> scope,
            FlowExecutionContext                                                        execution,
            object                                                                      entity,
            string                                                                      process,
            CancellationToken                                                           ct
        );
    }

    private sealed class SourceWorker<TSourceEntity> : ISourceWorker
        where TSourceEntity : class, ICanonicalName
    {
        public async Task ValidateStartAsync(
            IServiceProvider provider,
            IUnitOfWork unitOfWork,
            SchemataProcessSource binding,
            CancellationToken ct
        ) {
            var repository = provider.GetRequiredService<IRepository<TSourceEntity>>();
            repository.Join(unitOfWork);
            var entity = await repository.FirstOrDefaultAsync(
                query => query.Where(source => source.CanonicalName == binding.Source), ct,
                new QueryOptions(IgnoreOwner: true, IgnoreSoftDelete: true));
            if (entity is null) {
                throw SchemataResourceErrors.NotFound<TSourceEntity>(binding.Source);
            }
            if (entity is IConcurrency concurrency) {
                RequireSourceStamp(binding, concurrency.Timestamp, binding.Source);
            }
        }

        public async Task AdviseAsync(
            IServiceProvider      provider,
            IUnitOfWork           unitOfWork,
            FlowExecutionContext  execution,
            FlowTransitionContext context,
            string                source,
            AdviceContext         advice,
            CancellationToken     ct
        ) {
            var repository = provider.GetRequiredService<IRepository<TSourceEntity>>();

            TSourceEntity? entity;
            if (execution.TouchedSources.TryGetValue((typeof(TSourceEntity), source), out var touched)) {
                entity = (TSourceEntity)touched;
            } else {
                repository.Join(unitOfWork);
                entity = await repository.FirstOrDefaultAsync(
                    query => query.Where(current => current.CanonicalName == source), ct,
                    new QueryOptions(IgnoreOwner: true, IgnoreSoftDelete: true));
            }

            if (entity is null) {
                return;
            }

            if (entity is IConcurrency concurrency) {
                var processName = context.Snapshot.Process.CanonicalName
                    ?? throw new InvalidOperationException("Process canonical name is required.");
                await execution.TrackSourceStampAsync(processName, typeof(TSourceEntity), source, concurrency.Timestamp, ct);
            }

            await Advisor.For<IFlowSourceAdvisor<TSourceEntity>>().RunAsync(advice, context, entity, ct);
        }

        public async Task FlushAsync(
            IServiceProvider                                                            provider,
            FlowPersistenceScope<TProcess, TToken, TTransition, TCompensation, TSource> scope,
            FlowExecutionContext                                                        execution,
            object                                                                      entity,
            string                                                                      process,
            CancellationToken                                                           ct
        ) {
            var unitOfWork = scope.UnitOfWork;
            var source   = (TSourceEntity)entity;
            var sources  = provider.GetRequiredService<IRepository<TSourceEntity>>();
            sources.Join(unitOfWork);

            var canonical = source.CanonicalName;
            if (string.IsNullOrEmpty(canonical)) {
                return;
            }

            var type = FlowSourceTypeNames.ToName(typeof(TSourceEntity));
            var rows = new List<TSource>();
            await foreach (var row in scope.Sources.ListAsync<TSource>(
                               query => query.Where(binding => binding.Process == process
                                                           && binding.Source == canonical
                                                           && binding.SourceType == type), ct,
                               new QueryOptions(IgnoreOwner: true))) {
                rows.Add(row);
            }
            foreach (var staged in scope.StagedSourceBindings) {
                if (staged.Source != canonical || staged.SourceType != type) continue;
                var index = rows.FindIndex(row => row.Uid == staged.Uid);
                if (index < 0) rows.Add(staged);
                else rows[index] = staged;
            }

            if (source is IConcurrency concurrent) {
                var initial = execution.InitialSourceStamps.TryGetValue((typeof(TSourceEntity), canonical), out var stamp)
                    ? stamp : concurrent.Timestamp;
                foreach (var row in rows) {
                    if (scope.FindSourceBinding(row.Process, row.Token, row.Name)?.Uid == row.Uid) continue;
                    RequireSourceStamp(row, initial, canonical);
                }
            }

            // The bound business entity is a resource: write-back enters the mutation pipeline so
            // its committed advisors fire, staged on the outer flow unit of work.
            var applied = await provider.GetRequiredService<IResourceMutation<TSourceEntity>>().UpdateAsync(source, unitOfWork, ct: ct);

            if (applied != MutationResult.Applied || source is not IConcurrency stamped) {
                return;
            }

            // The new concurrency stamp is final only at the provider's write boundary: LinqToDB
            // rotates it when the staged SQL executes, EF at unit-of-work commit. The save
            // preparation projects the final stamp onto each binding row inside the same
            // transaction, after rotation and before the save.
            var bindingMutation = scope.Mutation<TSource>();
            foreach (var row in rows) {
                unitOfWork.AddSavePreparation(() => row.SourceTimestamp = stamped.Timestamp);
                if (await bindingMutation.UpdateAsync(row, unitOfWork, ct: ct) == MutationResult.Applied) {
                    scope.TrackSourceBinding(row);
                }
            }
        }
    }
}
