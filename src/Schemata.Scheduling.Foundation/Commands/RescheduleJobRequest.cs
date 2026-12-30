using Schemata.Dispatch;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Scheduling.Foundation.Commands;

/// <summary>Requests re-arming of a persisted job.</summary>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
/// <param name="Job">Persisted job to re-arm.</param>
public sealed record RescheduleJobRequest<TJob>(TJob Job) : ICommand
    where TJob : SchemataJob;
