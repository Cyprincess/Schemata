using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Scheduling.Skeleton;

namespace Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;

public sealed class FailingJob : IScheduledJob
{
    public const string Key = "jobs.failing";

    public int Attempts { get; private set; }

    public Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
        Attempts++;
        throw new InvalidOperationException("body exploded");
    }
}
