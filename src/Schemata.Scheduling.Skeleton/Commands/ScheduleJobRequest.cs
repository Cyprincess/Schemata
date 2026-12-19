using System.Collections.Generic;
using Schemata.Entity.Repository;
using Schemata.Messaging.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Scheduling.Skeleton.Commands;

/// <summary>Requests scheduling of a job and its next pending execution.</summary>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
/// <param name="Job">Job definition to schedule.</param>
/// <param name="Variables">Variables supplied by the variables overload.</param>
/// <param name="ReplaceVariables">Whether <paramref name="Variables" /> replaces the value already stored on <paramref name="Job" />.</param>
public sealed record ScheduleJobRequest<TJob>(
    TJob                                  Job,
    IReadOnlyDictionary<string, string?>? Variables,
    bool                                  ReplaceVariables = false
) : ICommand
    where TJob : SchemataJob
{
    /// <summary>Participating transaction; schedule and occurrence writes must enlist or fail.</summary>
    public IUnitOfWork? UnitOfWork { get; init; }
}
