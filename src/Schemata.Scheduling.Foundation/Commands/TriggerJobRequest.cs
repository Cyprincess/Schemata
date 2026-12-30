using Schemata.Dispatch;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Scheduling.Foundation.Commands;

/// <summary>Requests a one-shot execution of a registered job key.</summary>
/// <typeparam name="TExecution">The persisted execution entity type registered by the host.</typeparam>
/// <param name="JobKey">Stable key of the registered job type.</param>
/// <param name="Input">Serializable per-fire input fields.</param>
public sealed record TriggerJobRequest<TExecution>(
    string          JobKey,
    JobTriggerInput Input
) : ICommand<TExecution>
    where TExecution : SchemataJobExecution;
