using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Attributes;

namespace Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;

[ScheduledJob(Key)]
public sealed class SuccessJob : IScheduledJob
{
    public const string Key    = "jobs.success";
    public const string Output = """{"status":"done"}""";

    public Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
        context.Execution!.Output = Output;

        return Task.CompletedTask;
    }
}