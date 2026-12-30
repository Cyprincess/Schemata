#nullable enable

using System;
using Schemata.Dispatch;
using Schemata.Flow.Skeleton.Models;

namespace Schemata.Flow.Foundation.Commands;

/// <summary>Requests execution of an internal Flow timer continuation for one scheduled occurrence.</summary>
/// <param name="ProcessCanonicalName">Canonical name of the target process.</param>
/// <param name="Token">Canonical token name addressed by the timer binding.</param>
/// <param name="Element">Name of the timer catch or boundary event within the process definition.</param>
/// <param name="Trigger">Timer event definition that fired.</param>
/// <param name="Job">Canonical name of the scheduled job owning this timer binding.</param>
/// <param name="ScheduleVersion">Schedule generation recorded on the fired execution occurrence.</param>
/// <param name="ExecutionUid">Unique identifier of the fired execution occurrence for durable deduplication.</param>
public sealed record RunTimerRequest(
    string          ProcessCanonicalName,
    string          Token,
    string          Element,
    TimerDefinition Trigger,
    string          Job,
    Guid            ScheduleVersion,
    Guid            ExecutionUid
) : ICommand<ProcessSnapshot>, IProcessScoped;
