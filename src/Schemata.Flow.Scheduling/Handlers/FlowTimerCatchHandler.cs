﻿#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Flow.Scheduling.Runtime;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Flow.Skeleton;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Flow.Scheduling.Handlers;

/// <summary>
///     Delivers timer catches through the scheduler. Schedules and cancels jobs for BPMN intermediate
///     and boundary timer catches as instances transition; a transition that touches no timer catch
///     never reaches the scheduler.
/// </summary>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
/// <typeparam name="TExecution">The persisted execution entity type registered by the host.</typeparam>
public sealed class FlowTimerCatchHandler<TJob, TExecution> : IFlowCatchHandler
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    static FlowTimerCatchHandler() {
        FlowSchedulingLocalization.EnsureRegistered();
    }

    private readonly IServiceProvider _services;

    /// <summary>Creates a handler that schedules Flow timer jobs through the service provider.</summary>
    public FlowTimerCatchHandler(IServiceProvider services) {
        _services = services;
    }

    #region IFlowCatchHandler Members

    public bool Handles(FlowCatchKind kind) { return kind is FlowCatchKind.Timer; }

    public async ValueTask ArmAsync(FlowTransitionContext context, CancellationToken ct = default) {
        var process    = context.Snapshot.Process;
        var token      = context.Token;
        var definition = context.Definition;

        var previousTimerJobs = new List<string>();
        if (!string.IsNullOrEmpty(context.PreviousWaitingAtName)
         && context.PreviousWaitingAtName != token.WaitingAtName
         && definition is not null) {
            var previousElement = definition.AllElements.FirstOrDefault(e => e.Name == context.PreviousWaitingAtName);
            foreach (var (elementName, _) in ResolveWaitingTimers(previousElement, definition)) {
                previousTimerJobs.Add(JobName(process, elementName, token.CanonicalName));
            }
        }

        var previousState = PreviousStateOf(context);
        var leftActiveHost = !string.IsNullOrEmpty(previousState)
                          && (previousState != token.StateName
                           || !string.Equals(token.Status, "Active", StringComparison.Ordinal));
        if (definition is not null
         && leftActiveHost
         && definition.AllElements.FirstOrDefault(e => e.Name == previousState) is Activity previousHost) {
            foreach (var (elementName, _) in ResolveBoundaryTimers(previousHost, definition)) {
                previousTimerJobs.Add(JobName(process, elementName, token.CanonicalName));
            }
        }

        var timers = new List<(string ElementName, TimerDefinition Definition)>();
        if (!string.IsNullOrEmpty(token.WaitingAtName) && definition is not null) {
            var sameWait      = string.Equals(context.PreviousWaitingAtName, token.WaitingAtName, StringComparison.Ordinal);
            var reenteredWait = sameWait && ReenteredWait(context);
            if (!sameWait || reenteredWait) {
                var waitingElement = definition.AllElements.FirstOrDefault(e => e.Name == token.WaitingAtName);
                timers.AddRange(ResolveWaitingTimers(waitingElement, definition));
            }
        }
        if (timers.Count == 0
         && definition is not null
         && string.Equals(token.Status, "Active", StringComparison.Ordinal)
         && definition.AllElements.FirstOrDefault(e => e.Name == token.StateName) is Activity host) {
            var sameActiveHost = string.Equals(previousState, token.StateName, StringComparison.Ordinal);
            var reenteredHost  = sameActiveHost && ReenteredHost(context, token.StateName);
            if (!sameActiveHost || reenteredHost) {
                timers.AddRange(ResolveBoundaryTimers(host, definition));
            }
        }

        if (previousTimerJobs.Count == 0 && timers.Count == 0) {
            return;
        }

        // The scheduler is this handler's own dependency, so its absence is reported here rather than
        // inferred by the runtime from which packages happen to be installed.
        var scheduler = _services.GetService<IScheduler<TJob, TExecution>>();
        if (scheduler is null) {
            throw new FailedPreconditionException(
                FlowResources.FLOW_TIMER_REQUIRES_SCHEDULING,
                new Dictionary<string, string?> { ["name"] = process.CanonicalName });
        }

        var transaction = context.UnitOfWork
                       ?? throw new FailedPreconditionException("Flow timers require a participating schedule transaction.");
        var scheduleTransaction = _services.GetService<IScheduleTransaction<TJob, TExecution, IUnitOfWork>>()
                               ?? throw new FailedPreconditionException("Flow timers require an IScheduleTransaction participant.");

        if (previousTimerJobs.Count > 0) {
            var jobs = _services.GetRequiredService<IRepository<TJob>>();
            jobs.Join(transaction);
            foreach (var previousTimerJob in previousTimerJobs.Distinct(StringComparer.Ordinal)) {
                var job = await jobs.FirstOrDefaultAsync(query => query.Where(row => row.Key == previousTimerJob), ct,
                    new(IgnoreCache: true));
                if (job?.CanonicalName is { } canonical) {
                    await scheduleTransaction.UnscheduleAsync(canonical, transaction, ct);
                }
            }
        }

        if (timers.Count == 0) {
            return;
        }

        var jobKey = _services.GetRequiredService<IScheduledJobRegistry>().ResolveKey(typeof(FlowTimerJob<TJob>));
        if (string.IsNullOrWhiteSpace(jobKey)) {
            throw new FailedPreconditionException("Flow timer job key is not registered.");
        }

        var serializerOptions = _services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        foreach (var (elementName, timerDefinition) in timers) {
            var (timerJob, timerVariables) = CreateTimerJob(process, token.CanonicalName, elementName, timerDefinition, jobKey, serializerOptions);
            await scheduleTransaction.ScheduleAsync(timerJob, timerVariables, replaceVariables: true, transaction, ct);
        }
    }

    #endregion

    private static string JobName(SchemataProcess process, string elementName, string tokenCanonical) {
        if (process.CanonicalName is not { } canonicalName) {
            throw new InvalidOperationException(
                $"A timer catch cannot be scheduled for process '{process.Name}' because it has no canonical name.");
        }

        return FlowTimerBinding.Slot(canonicalName, tokenCanonical, elementName);
    }

    private static (TJob Job, Dictionary<string, string?> Variables) CreateTimerJob(
        SchemataProcess       process,
        string                token,
        string                elementName,
        TimerDefinition       timerDefinition,
        string?               jobKey,
        JsonSerializerOptions serializerOptions
    ) {
        var job = new TJob {
            Key    = JobName(process, elementName, token),
            JobKey = jobKey,
            Subject = process.CanonicalName,
            State  = JobState.Active,
        };
        ScheduleDefinitionMapper.ApplyToJob(TimerDefinitionConverter.ToSchedule(timerDefinition), job);
        return (job, FlowTimerBinding.ToVariables(process.CanonicalName, token, elementName, timerDefinition, serializerOptions));
    }

    private static string? PreviousStateOf(FlowTransitionContext context) {
        return context.Snapshot.Transitions
                      .Where(transition => transition.Token == context.Token.CanonicalName)
                      .Select(transition => transition.Previous)
                      .FirstOrDefault();
    }

    private static bool ReenteredWait(FlowTransitionContext context) {
        return context.Snapshot.Transitions.Any(transition =>
            transition.Token == context.Token.CanonicalName
            && transition.Kind == TransitionKind.Move
            && !string.IsNullOrEmpty(transition.Posterior));
    }

    private static bool ReenteredHost(FlowTransitionContext context, string stateName) {
        return context.Snapshot.Transitions.Any(transition =>
            transition.Token == context.Token.CanonicalName
            && transition.Kind == TransitionKind.Move
            && string.Equals(transition.Posterior, stateName, StringComparison.Ordinal));
    }

    private static IEnumerable<(string ElementName, TimerDefinition Definition)> ResolveBoundaryTimers(
        Activity          host,
        ProcessDefinition definition
    ) {
        foreach (var evt in definition.AllElements.OfType<FlowEvent>()) {
            if (evt is {
                    Position: EventPosition.Boundary,
                    Definition: TimerDefinition timerDefinition,
                } && ReferenceEquals(evt.AttachedTo, host)) {
                yield return (evt.Name, timerDefinition);
            }
        }
    }
    private static IEnumerable<(string ElementName, TimerDefinition Definition)> ResolveWaitingTimers(
        FlowElement?      element,
        ProcessDefinition definition
    ) {
        // A token waiting at an event-based gateway is armed for the gateway's outgoing
        // intermediate timer catches, matching the event bridge's catch resolution.
        switch (element) {
            case FlowEvent { Position: EventPosition.IntermediateCatch, Definition: TimerDefinition timer } catchEvent:
                yield return (catchEvent.Name, timer);
                yield break;
            case EventBasedGateway gateway:
                foreach (var flow in definition.AllFlows.Where(flow => flow.Source == gateway)) {
                    if (flow.Target is FlowEvent {
                            Position: EventPosition.IntermediateCatch, Definition: TimerDefinition gatewayTimer,
                        } gatewayCatch) {
                        yield return (gatewayCatch.Name, gatewayTimer);
                    }
                }

                yield break;
        }
    }
}
