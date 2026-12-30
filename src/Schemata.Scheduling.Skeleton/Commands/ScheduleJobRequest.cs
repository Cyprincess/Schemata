using System.Collections.Generic;
using System.Text.Json.Serialization;
using Schemata.Dispatch;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Scheduling.Skeleton.Commands;

/// <summary>Requests scheduling of a job and its next pending execution.</summary>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
/// <param name="Job">Job definition to schedule.</param>
/// <param name="Variables">Variables supplied by the variables overload, preserving exact key casing.</param>
/// <param name="ReplaceVariables">Whether <paramref name="Variables" /> replaces the value already stored on <paramref name="Job" />.</param>
/// <param name="Expected">Optional job identity and version that must match the stored slot.</param>
public sealed record ScheduleJobRequest<TJob>(
    TJob                             Job,
    KeyValuePair<string, string?>[]? Variables,
    bool                             ReplaceVariables = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ScheduleRevision? Expected = null
) : ICommand<TJob>
    where TJob : SchemataJob;
