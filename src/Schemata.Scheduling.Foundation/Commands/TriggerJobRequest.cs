using System;
using Schemata.Messaging.Skeleton;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Scheduling.Foundation.Commands;

/// <summary>Requests a one-shot execution of a registered job type.</summary>
/// <typeparam name="TExecution">The persisted execution entity type registered by the host.</typeparam>
/// <param name="JobType">CLR job type selected by the generic scheduler facade.</param>
/// <param name="Context">Per-fire execution context, including the job to address.</param>
public sealed record TriggerJobRequest<TExecution>(
    Type       JobType,
    JobContext Context
) : ICommand<TExecution>
    where TExecution : SchemataJobExecution;
