using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
public partial class SchedulingInitializerShould
{
    [Fact]
    public async Task Expired_Inline_Settlement_Restores_Persisted_Propagator_Items_Before_Terminal_Commit() {
        var trace = new List<(string Step, string? Value)>();
        var propagator = new Mock<IMessageContextPropagator>();
        propagator.Setup(p => p.RestoreAsync(It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<IServiceProvider>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyDictionary<string, string?> items, IServiceProvider services, CancellationToken _) => {
                var value = items["custom.audit"];
                services.GetRequiredService<RecoveryContext>().Value = value;
                trace.Add(("restore", value));
                return ValueTask.CompletedTask;
            });
        var update = new Mock<IRepositoryUpdateAdvisor<SchemataJobExecution>>();
        update.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<IRepository<SchemataJobExecution>>(),
                It.IsAny<SchemataJobExecution>(), It.IsAny<MutationOptions>(), It.IsAny<CancellationToken>()))
            .Returns((AdviceContext context, IRepository<SchemataJobExecution> _, SchemataJobExecution _,
                MutationOptions _, CancellationToken _) => {
                trace.Add(("update", context.ServiceProvider.GetRequiredService<RecoveryContext>().Value));
                return Task.FromResult(AdviseResult.Continue);
            });
        var committed = new Mock<IRepositoryCommittedAdvisor<SchemataJobExecution>>();
        committed.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<IRepository<SchemataJobExecution>>(),
                It.IsAny<MutationOptions>(), It.IsAny<CancellationToken>()))
            .Returns((AdviceContext context, IRepository<SchemataJobExecution> _, MutationOptions _, CancellationToken _) => {
                trace.Add(("commit", context.ServiceProvider.GetRequiredService<RecoveryContext>().Value));
                return Task.FromResult(AdviseResult.Continue);
            });
        await using var fixture = new SchedulingFixture(executionUpdate: update.Object, configure: services => services
            .AddScoped(_ => new RecoveryContext()).AddSingleton(propagator.Object).AddSingleton(committed.Object));
        await fixture.InitializeAsync();
        var (uid, _) = await SeedAsync(fixture, fixture.Clock.Now.AddSeconds(-1), new() { ["custom.audit"] = "persisted" });
        trace.Clear();

        await Initializer(fixture).StartAsync(default);

        var row = await ReadAsync(fixture, uid);
        Assert.Equal(ExecutionState.Failed, row.State);
        Assert.Null(row.LeaseExpireTime);
        Assert.Equal(new (string, string?)[] { ("restore", "persisted"), ("update", "persisted"), ("commit", "persisted") }, trace);
    }

    [Theory]
    [InlineData(true, ExecutionState.Failed)]
    [InlineData(false, ExecutionState.Running)]
    [InlineData(null, ExecutionState.Running)]
    public async Task Restart_Fails_Only_Expired_Inline_Ownership(bool? expired, ExecutionState expected) {
        await using var fixture = new SchedulingFixture();
        await fixture.InitializeAsync();
        DateTime? expiry = expired is null ? null : fixture.Clock.Now.AddMinutes(expired.Value ? -1 : 10);
        var (uid, stamp) = await SeedAsync(fixture, expiry);

        await Initializer(fixture).StartAsync(default);

        var row = await ReadAsync(fixture, uid);
        Assert.Equal(expected, row.State);
        if (expired == true) {
            Assert.Equal(fixture.Clock.Now, row.EndTime);
            Assert.Null(row.LeaseExpireTime);
            Assert.Contains("ownership expired", row.RecentError);
        } else {
            Assert.Equal(stamp, row.Timestamp);
            Assert.Null(row.EndTime);
            Assert.Equal(expiry, row.LeaseExpireTime);
        }
    }

    private static SchedulingInitializer<SchemataJob, SchemataJobExecution> Initializer(SchedulingFixture fixture) =>
        fixture.Services.GetServices<IHostedService>().OfType<SchedulingInitializer<SchemataJob, SchemataJobExecution>>().Single();

    private static async Task<(Guid Uid, Guid Stamp)> SeedAsync(
        SchedulingFixture fixture, DateTime? expiry, Dictionary<string, string?>? context = null
    ) {
        var (repository, scope) = fixture.CreateScope<SchemataJobExecution>();
        using (scope) {
            var row = new SchemataJobExecution {
                State = ExecutionState.Running, Method = "inline", StartTime = fixture.Clock.Now.AddHours(-1),
                LeaseExpireTime = expiry, MessageContext = context,
            };
            await repository.AddAsync(row);
            await repository.CommitAsync();
            return (row.Uid, row.Timestamp);
        }
    }

    private static async Task<SchemataJobExecution> ReadAsync(SchedulingFixture fixture, Guid uid) {
        await using var scope = fixture.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
        var row = await store.FindAsync(uid, default);
        Assert.NotNull(row);
        return row;
    }

    private sealed class RecoveryContext
    {
        public string? Value { get; set; }
    }
}
