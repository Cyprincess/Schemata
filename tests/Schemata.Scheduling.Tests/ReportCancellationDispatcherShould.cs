using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Runtime;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Tests;

public class ReportCancellationDispatcherShould
{
    [Fact]
    public async Task Dispatcher_Preserves_Cancelled_State_After_Job_Returns() {
        var storage = new CancellationStorage();
        var registry = new DefaultScheduledJobRegistry();
        registry.Register<CancellingJob>("schemata.report.generate");
        var jobs = new Mock<IRepository<SchemataJob>>();
        jobs.Setup(r => r.FirstOrDefaultAsync(
                       It.IsAny<Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>>>(),
                       It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .Returns(ValueTask.FromResult<SchemataJob?>(null));
        var services = new ServiceCollection().AddScoped(typeof(IResourceMutation<>), typeof(ResourceMutation<>))
                                              .AddScoped<IRepository<SchemataJobExecution>>(_ => CreateRepository(storage).Object)
                                               .AddSingleton<IScheduledJobRegistry>(registry)
                                               .AddSingleton(new CancellingJob(storage.Cancel))
                                               .AddSingleton(jobs.Object)
                                               .AddSingleton<IScheduler>(Mock.Of<IScheduler>())
                                               .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>().AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
                                               .AddSchemataScheduling()
                                               .AddSchemataSchedulingRepositoryStore()
                                               .BuildServiceProvider();
        var dispatcher = new JobExecutionDispatcher<SchemataJob, SchemataJobExecution>(services);

        await dispatcher.DispatchPendingAsync(CancellationToken.None);

        Assert.Equal(ExecutionState.Cancelled, storage.Stored.State);
    }

    private static Mock<IRepository<SchemataJobExecution>> CreateRepository(CancellationStorage storage) {
        var repository = new Mock<IRepository<SchemataJobExecution>>();
        repository.Setup(r => r.ListAsync(
                              It.IsAny<Func<IQueryable<SchemataJobExecution>, IQueryable<SchemataJobExecution>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<SchemataJobExecution>, IQueryable<SchemataJobExecution>> query, CancellationToken _, QueryOptions _) => {
                      return ToAsync(query(new[] { storage.DispatchCopy }.AsQueryable()));
                  });
        repository.MatchRows(() => [storage.Stored]);
        repository.Setup(r => r.UpdateAsync(It.IsAny<SchemataJobExecution>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()))
                  .Callback<SchemataJobExecution, CancellationToken, MutationOptions>((row, _, _) => storage.Update(row))
                  .ReturnsAsync(MutationResult.Applied);
        repository.Setup(r => r.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        repository.Setup(r => r.Begin()).Returns(() => {
            var unit = new Mock<IUnitOfWork>(MockBehavior.Strict);
            unit.Setup(u => u.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            unit.Setup(u => u.DisposeAsync()).Returns(ValueTask.CompletedTask);
            return unit.Object;
        });
        return repository;
    }

    private static async IAsyncEnumerable<SchemataJobExecution> ToAsync(IEnumerable<SchemataJobExecution> rows) {
        foreach (var row in rows) {
            yield return row;
            await Task.CompletedTask;
        }
    }

    private sealed class CancellingJob(Action cancel) : IScheduledJob
    {
        public Task ExecuteAsync(JobContext context, CancellationToken ct) {
            cancel();
            return Task.CompletedTask;
        }
    }

    private sealed class CancellationStorage
    {
        internal CancellationStorage() {
            Stored = new() {
                Uid       = Guid.NewGuid(),
                JobKey    = "schemata.report.generate",
                State     = ExecutionState.Pending,
                StartTime = DateTime.UtcNow.AddMinutes(-1),
                Timestamp = Guid.NewGuid(),
            };
            DispatchCopy = Copy(Stored);
        }

        internal SchemataJobExecution DispatchCopy { get; }

        internal SchemataJobExecution Stored { get; private set; }


        internal void Cancel() {
            Stored = Copy(Stored);
            Stored.State     = ExecutionState.Cancelled;
            Stored.Timestamp = Guid.NewGuid();
        }

        internal void Update(SchemataJobExecution row) {
            if (row.Timestamp != Stored.Timestamp) {
                throw new AbortedException();
            }

            Stored = Copy(row);
            Stored.Timestamp = Guid.NewGuid();
            row.Timestamp    = Stored.Timestamp;
        }

        private static SchemataJobExecution Copy(SchemataJobExecution source) {
            return new() {
                Uid       = source.Uid,
                JobKey    = source.JobKey,
                State     = source.State,
                StartTime = source.StartTime,
                LeaseExpireTime = source.LeaseExpireTime,
                Timestamp = source.Timestamp,
            };
        }
    }
}
