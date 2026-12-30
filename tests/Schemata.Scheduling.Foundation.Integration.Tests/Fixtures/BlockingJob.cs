using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Scheduling.Skeleton;

namespace Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;

public sealed class BlockingJob : IScheduledJob
{
    public const string Key = "jobs.blocking";

    private static readonly TimeSpan ReleaseTimeout = TimeSpan.FromSeconds(30);

    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    #region IScheduledJob Members

    public async Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
        Entered.SetResult();
        await Release.Task.WaitAsync(ReleaseTimeout, ct);
    }

    #endregion
}
