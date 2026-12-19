using Schemata.Entity.Repository;
using Schemata.Messaging.Skeleton;

namespace Schemata.Scheduling.Skeleton.Commands;

/// <summary>Requests removal of a scheduled job and cancellation of its future pending executions.</summary>
/// <param name="JobCanonicalName">Canonical name of the job to unschedule.</param>
public sealed record UnscheduleJobRequest(string JobCanonicalName) : ICommand
{
    /// <summary>Participating transaction; cancellation writes must enlist or fail.</summary>
    public IUnitOfWork? UnitOfWork { get; init; }
}
