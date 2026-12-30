using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Scheduling.Skeleton;

namespace Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;

public sealed class GatedJob : IScheduledJob
{
    public const string Key = "jobs.gated";

    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource<string> ProducedOutput { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
        Entered.SetResult();
        await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        context.Execution!.Output = """{"winner":"stale claimant"}""";
        ProducedOutput.SetResult(context.Execution.Output);
    }
}