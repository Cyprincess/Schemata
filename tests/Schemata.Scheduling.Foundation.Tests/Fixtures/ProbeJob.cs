using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Scheduling.Skeleton;

namespace Schemata.Scheduling.Foundation.Tests.Fixtures;

public sealed class ProbeJob<TPayload> : IScheduledJob
    where TPayload : class
{
    public Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) { return Task.CompletedTask; }
}