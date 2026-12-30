using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Core.Building;
using Schemata.Entity.Repository;
using Schemata.Expressions.Aip;
using Schemata.Resource.Foundation;
using Schemata.Resource.Skeleton;
using Schemata.Resource.Tests.Fixtures;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

using Schemata.Abstractions.Advisors;
namespace Schemata.Resource.Tests;

public class PurgeJobShould
{
    [Fact]
    public async Task Invoke_Persists_Request_And_Returns_Pending_Operation() {
        JobContext? staged = null;
        var uid = Guid.NewGuid();
        var execution = new SchemataJobExecution {
            Uid           = uid,
            Name          = uid.ToString("n"),
            CanonicalName = $"operations/{uid:n}",
            State         = ExecutionState.Pending,
        };
        var scheduler = new Mock<IScheduler>();
        scheduler.Setup(s => s.TriggerAsync<PurgeJob<ParentTrashStudent>>(
                            It.IsAny<JobContext>(), It.IsAny<CancellationToken>()))
                 .Callback((JobContext context, CancellationToken _) => staged = context)
                 .ReturnsAsync(execution);

        using var services = new ServiceCollection()
                            .AddSchemataJsonSerializer(_ => { })
                            .AddSingleton(scheduler.Object)
                            .BuildServiceProvider();
        var advice  = new AdviceContext(services);
        var handler = new PurgeHandler<ParentTrashStudent>(services);

        var operation = await handler.HandleAsync(
            new() {
                Filter = "*", Language = "aip", Parent = "schools/one", Force = false,
            }, advice,
            CancellationToken.None);

        Assert.NotNull(staged);
        Assert.Equal("purge", staged.Method);
        Assert.NotEqual(Guid.Empty, staged.ExecutionUid);
        Assert.NotNull(staged.ArgsJson);
        var args = JsonSerializer.Deserialize<PurgeOperationArgs>(staged.ArgsJson, SchemataJson.Default);
        Assert.NotNull(args);
        Assert.Equal("*", args.Filter);
        Assert.Equal("aip", args.Language);
        Assert.Equal("schools/one", args.Parent);
        Assert.False(args.Force);
        Assert.Equal(execution.CanonicalName, operation.CanonicalName);
        Assert.False(operation.Done);
    }

    [Fact]
    public async Task Execute_IncompatibleLiteral_ThrowsInvalidFilter() {
        using var services = new ServiceCollection()
                            .AddSchemataJsonSerializer(_ => { })
                            .AddAipExpressions()
                            .Configure<SchemataResourceOptions>(options => options.Expressions.Enable("aip"))
                            .BuildServiceProvider();
        var repository = new Mock<IRepository<ParentTrashStudent>>();
        var job        = new PurgeJob<ParentTrashStudent>(repository.Object, services);

        var error = await Assert.ThrowsAsync<ValidationException>(() => job.ExecuteAsync(new() {
            ArgsJson = "{\"filter\":\"age = 'hello'\",\"language\":\"aip\",\"force\":false}",
        }, new global::Schemata.Abstractions.Advisors.AdviceContext(new global::Microsoft.Extensions.DependencyInjection.ServiceCollection().BuildServiceProvider()), CancellationToken.None));

        var detail    = Assert.Single(error.Details!.OfType<BadRequestDetail>());
        var violation = Assert.Single(detail.FieldViolations!);
        Assert.Equal("filter", violation.Field);
        Assert.Equal(ResourceResources.INVALID_FILTER, violation.Reason);
    }

    [Fact]
    public async Task Preview_WithParent_OnlyCountsAndSamplesMatchingChildren() {
        var rows = new[] {
            Entity("one", "a"),
            Entity("two", "b"),
        };
        var repository = new Mock<IRepository<ParentTrashStudent>>();
        repository.Setup(r => r.LongCountAsync(
                              It.IsAny<Func<IQueryable<ParentTrashStudent>, IQueryable<ParentTrashStudent>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<ParentTrashStudent>, IQueryable<ParentTrashStudent>> query, CancellationToken _, QueryOptions _) =>
                      new(query(rows.AsQueryable()).LongCount()));
        repository.Setup(r => r.ListAsync(
                              It.IsAny<Func<IQueryable<ParentTrashStudent>, IQueryable<ParentTrashStudent>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<ParentTrashStudent>, IQueryable<ParentTrashStudent>> query, CancellationToken _, QueryOptions _) =>
                      ToAsyncEnumerable(query(rows.AsQueryable())));
        using var services = new ServiceCollection()
                            .AddSchemataJsonSerializer(_ => { })
                            .AddSingleton(repository.Object)
                            .BuildServiceProvider();
        var job = new PurgeJob<ParentTrashStudent>(repository.Object, services);
        var execution = new SchemataJobExecution();

        await job.ExecuteAsync(new() {
            ArgsJson = "{\"filter\":\"*\",\"parent\":\"schools/one\",\"force\":false}",
            Execution = execution,
        }, new global::Schemata.Abstractions.Advisors.AdviceContext(new global::Microsoft.Extensions.DependencyInjection.ServiceCollection().BuildServiceProvider()), CancellationToken.None);

        Assert.NotNull(execution.Output);
        var result = JsonSerializer.Deserialize<PurgeResponse>(execution.Output, SchemataJson.Default);
        Assert.NotNull(result);
        Assert.Equal(1, result.PurgeCount);
        Assert.Equal(["schools/one/students/a"], result.PurgeSample);
        repository.Verify(r => r.RemoveAsync(It.IsAny<ParentTrashStudent>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Never);
        repository.Verify(r => r.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PurgeHandler_Throws_FailedPrecondition_When_Scheduler_Is_Absent() {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var handler = new PurgeHandler<ParentTrashStudent>(services);

        var error = await Assert.ThrowsAsync<FailedPreconditionException>(
            () => handler.HandleAsync(new() { Filter = "*" }, new(services), CancellationToken.None));

        Assert.Equal(412, error.Code);
    }

    private static ParentTrashStudent Entity(string school, string name) {
        return new() {
            School = school,
            Name = name,
            CanonicalName = $"schools/{school}/students/{name}",
            DeleteTime = DateTime.UtcNow,
        };
    }

    private static async IAsyncEnumerable<T> ToAsyncEnumerable<T>(IEnumerable<T> source) {
        foreach (var item in source) {
            yield return item;
            await Task.Yield();
        }
    }

    [CanonicalName("schools/{school}/students/{student}")]
    public sealed class ParentTrashStudent : ICanonicalName, ISoftDelete
    {
        public string? School        { get; set; }
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
        public int     Age          { get; set; }
        public DateTime? DeleteTime  { get; set; }
        public DateTime? PurgeTime   { get; set; }
    }
}
