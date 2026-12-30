using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;

namespace Schemata.Scheduling.Skeleton;

/// <summary>The unit of work dispatched by <see cref="IScheduler" /> on each fire.</summary>
public interface IScheduledJob
{
    /// <summary>Executes the job body for the supplied <paramref name="context" /> within <paramref name="parent" />.</summary>
    Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct);
}
