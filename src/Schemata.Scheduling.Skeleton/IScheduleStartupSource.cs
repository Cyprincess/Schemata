using System.Collections.Generic;
using System.Threading;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Scheduling.Skeleton;

/// <summary>A startup schedule declaration submitted to Scheduling during host initialization.</summary>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
/// <param name="Job">The job definition to schedule.</param>
/// <param name="Variables">The variables mirrored onto the job and its executions.</param>
public sealed record ScheduleDeclaration<TJob>(TJob Job, IReadOnlyDictionary<string, string?> Variables)
    where TJob : SchemataJob
{
    /// <summary>Optional stored generation that the declaration may replace.</summary>
    public ScheduleRevision? Expected { get; init; }
}

/// <summary>Provides startup schedule declarations consumed by Scheduling during host initialization.</summary>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
/// <typeparam name="TExecution">The persisted execution entity type registered by the host.</typeparam>
public interface IScheduleStartupSource<TJob, TExecution>
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    /// <summary>Lists the effective schedule declarations to arm at startup.</summary>
    /// <param name="ct">A cancellation token.</param>
    IAsyncEnumerable<ScheduleDeclaration<TJob>> ListAsync(CancellationToken ct = default);
}
