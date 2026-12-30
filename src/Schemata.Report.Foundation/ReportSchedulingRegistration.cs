using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Report.Foundation;

/// <summary>Records the job and scheduler types registered when report scheduling is enabled.</summary>
/// <param name="JobType">The host-configured job entity type.</param>
/// <param name="SchedulerType">The closed typed scheduler contract for the selected job and execution types.</param>
public sealed record ReportSchedulingRegistration(Type JobType, Type SchedulerType)
{
    internal Func<IServiceProvider, string, CancellationToken, ValueTask<SchemataJob?>>? ReadJob { get; init; }
}
