using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Scheduling.Skeleton;

/// <summary>
///     Enlists schedule registration and revocation into a caller-owned transaction without
///     committing, rolling back, or retrying that transaction independently.
/// </summary>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
/// <typeparam name="TExecution">The persisted execution entity type registered by the host.</typeparam>
/// <typeparam name="TTransaction">The caller's transaction type.</typeparam>
public interface IScheduleTransaction<TJob, TExecution, in TTransaction>
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    /// <summary>Stages scheduling <paramref name="job" /> and its next pending occurrence in <paramref name="transaction" />.</summary>
    Task ScheduleAsync(
        TJob                                  job,
        IReadOnlyDictionary<string, string?>? variables,
        bool                                  replaceVariables,
        TTransaction                          transaction,
        CancellationToken                     ct = default);

    /// <summary>Stages revoking <paramref name="jobCanonicalName" /> and its pending occurrences in <paramref name="transaction" />.</summary>
    Task UnscheduleAsync(
        string            jobCanonicalName,
        TTransaction      transaction,
        CancellationToken ct = default);
}
