using System.Text.Json.Serialization;
using Schemata.Dispatch;

namespace Schemata.Scheduling.Skeleton.Commands;

/// <summary>Requests removal of a scheduled job and cancellation of its future pending executions.</summary>
/// <param name="JobCanonicalName">Canonical name of the job to unschedule.</param>
/// <param name="Expected">Optional job identity and version that must match the stored schedule.</param>
public sealed record UnscheduleJobRequest(
    string JobCanonicalName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ScheduleRevision? Expected = null
) : ICommand;
