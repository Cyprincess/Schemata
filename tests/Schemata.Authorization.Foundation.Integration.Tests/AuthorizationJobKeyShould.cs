using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Moq;
using Schemata.Authorization.Foundation.Services;
using Schemata.Scheduling.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public class AuthorizationJobKeyShould
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Cleanup_Default_Preserves_Execution_Options_And_Explicit_Schedules(bool before, bool explicitSchedule) {
        var builder = WebApplication.CreateBuilder();
        if (before) RegisterPolicy();
        builder.UseSchemata(schema => schema.UseSecurity().UseAuthorization());
        if (!before) RegisterPolicy();

        var tokens = new Mock<ITokenStore<SchemataToken>>();
        tokens.Setup(store => store.PruneAsync(CancellationToken.None)).ReturnsAsync(1);
        builder.Services.AddScoped(_ => tokens.Object);
        using var provider = builder.Services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var jobs = provider.GetRequiredService<IOptions<SchemataSchedulingOptions>>().Value.Jobs;
        var cleanup = Assert.Single(jobs, job => job.JobType == typeof(TokenCleanupJob<SchemataToken>) && job.Schedule is not null);
        var schedule = Assert.IsAssignableFrom<IScheduleDefinition>(cleanup.Schedule);
        var now = new DateTime(2026, 9, 9, 12, 23, 0, DateTimeKind.Utc);
        var first = now.AddMinutes(explicitSchedule ? 17 : 37);
        Assert.Equal(first, schedule.GetNextRunTime(now));
        Assert.Equal(first.AddMinutes(explicitSchedule ? 17 : 60), schedule.GetNextRunTime(first));
        Assert.Equal(3, cleanup.MaxAttempts);
        Assert.Equal(TimeSpan.FromSeconds(11), cleanup.RetryBackoff);
        Assert.Equal(TimeSpan.FromMinutes(2), cleanup.Lease);
        var job = Assert.IsAssignableFrom<IScheduledJob>(scope.ServiceProvider.GetRequiredService(cleanup.JobType));
        await job.ExecuteAsync(new(), new AdviceContext(scope.ServiceProvider), CancellationToken.None);
        tokens.Verify(store => store.PruneAsync(CancellationToken.None), Times.Once);

        void RegisterPolicy() => builder.Services.Configure<SchemataSchedulingOptions>(options => {
            options.Jobs.Add(new(typeof(TokenCleanupJob<SchemataToken>), explicitSchedule ? new PeriodicSchedule(TimeSpan.FromMinutes(17)) : null) {
                MaxAttempts = 3, RetryBackoff = TimeSpan.FromSeconds(11), Lease = TimeSpan.FromMinutes(2),
            });
            options.Jobs.Insert(explicitSchedule ? 0 : options.Jobs.Count, new(typeof(TokenCleanupJob<SchemataToken>)));
        });
    }


}
