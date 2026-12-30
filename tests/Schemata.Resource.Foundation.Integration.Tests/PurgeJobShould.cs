using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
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
using Schemata.Expressions.Skeleton;
using Schemata.Resource.Foundation;
using Schemata.Resource.Skeleton;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

using Schemata.Abstractions.Advisors;
namespace Schemata.Resource.Foundation.Integration.Tests;

public class PurgeJobShould
{
    [Fact]
    public async Task Invoke_Persists_Request_And_Returns_Pending_Operation() {
        JobContext? staged = null;
        var serverDue = new DateTime(2026, 6, 1, 14, 0, 0, DateTimeKind.Utc);
        var execution = new SchemataJobExecution {
            Uid           = Guid.Parse("00000000-0000-0000-0000-000000000001"),
            Name          = "server-assigned-purge",
            CanonicalName = "operations/server-assigned-purge",
            Method        = "purge",
            StartTime     = serverDue,
            State         = ExecutionState.Pending,
        };
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        scheduler.Setup(s => s.TriggerAsync<PurgeJob<ParentTrashStudent>>(
                            It.IsAny<JobContext>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                 .Callback((JobContext context, AdviceContext _, CancellationToken _) => staged = context)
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
        Assert.NotEqual($"operations/{staged.ExecutionUid:n}", operation.CanonicalName);
        Assert.NotNull(staged.ArgsJson);
        var args = JsonSerializer.Deserialize<PurgeOperationArgs>(staged.ArgsJson, SchemataJson.Default);
        Assert.NotNull(args);
        Assert.Equal("*", args.Filter);
        Assert.Equal("aip", args.Language);
        Assert.Equal("schools/one", args.Parent);
        Assert.False(args.Force);
        Assert.Equal("operations/server-assigned-purge", operation.CanonicalName);
        Assert.Equal("server-assigned-purge", operation.Name);
        Assert.Equal(serverDue, operation.Metadata?.StartTime);
        Assert.False(operation.Done);

        var writeFailure = new InvalidOperationException("write rejected");
        scheduler.Setup(s => s.TriggerAsync<PurgeJob<ParentTrashStudent>>(
                            It.IsAny<JobContext>(), advice, It.IsAny<CancellationToken>()))
                 .ThrowsAsync(writeFailure);
        Assert.Same(writeFailure, await Assert.ThrowsAsync<InvalidOperationException>(() =>
            handler.HandleAsync(new() { Filter = "*" }, advice, CancellationToken.None)));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        scheduler.Setup(s => s.TriggerAsync<PurgeJob<ParentTrashStudent>>(
                            It.IsAny<JobContext>(), advice, cts.Token))
                 .ThrowsAsync(new OperationCanceledException(cts.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            handler.HandleAsync(new() { Filter = "*" }, advice, cts.Token));
    }

    [Theory]
    [InlineData("aip")]
    [InlineData("test")]
    public async Task Execute_IncompatibleLiteral_ThrowsInvalidFilter(string language) {
        var tree = Mock.Of<IExpressionTree>();
        var compiler = new Mock<IExpressionCompiler>(MockBehavior.Strict);
        compiler.Setup(value => value.Parse("age = 'hello'")).Returns(tree);
        compiler.Setup(value => value.Compile<ParentTrashStudent, bool>(tree, null))
                .Throws(new ExpressionException("Incompatible literal."));
        using var services = new ServiceCollection()
                            .AddSchemataJsonSerializer(_ => { })
                            .AddAipExpressions()
                            .AddKeyedSingleton<IExpressionCompiler>("test", compiler.Object)
                            .AddKeyedSingleton("test", new ExpressionLanguageDescriptor("test", FilteringMode.Strict, 0))
                            .Configure<SchemataResourceOptions>(options => options.Expressions.Enable(language))
                            .BuildServiceProvider();
        var repository = new Mock<IRepository<ParentTrashStudent>>(MockBehavior.Strict);
        var job        = new PurgeJob<ParentTrashStudent>(repository.Object);

        var error = await Assert.ThrowsAsync<ValidationException>(() => job.ExecuteAsync(new() {
            ArgsJson = $$"""{"filter":"age = 'hello'","language":"{{language}}","force":false}""",
        }, new AdviceContext(services), CancellationToken.None));

        var detail    = Assert.Single(error.Details!.OfType<BadRequestDetail>());
        var violation = Assert.Single(detail.FieldViolations!);
        Assert.Equal("filter", violation.Field);
        Assert.Equal(ResourceResources.INVALID_FILTER, violation.Reason);
        repository.VerifyNoOtherCalls();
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
        var job = new PurgeJob<ParentTrashStudent>(repository.Object);
        var execution = new SchemataJobExecution();

        await job.ExecuteAsync(new() {
            ArgsJson = "{\"filter\":\"*\",\"parent\":\"schools/one\",\"force\":false}",
            Execution = execution,
        }, new AdviceContext(services), CancellationToken.None);

        Assert.NotNull(execution.Output);
        var result = JsonSerializer.Deserialize<PurgeResponse>(execution.Output, SchemataJson.Default);
        Assert.NotNull(result);
        Assert.Equal(1, result.PurgeCount);
        Assert.Equal(["schools/one/students/a"], result.PurgeSample);
        repository.Verify(r => r.RemoveAsync(It.IsAny<ParentTrashStudent>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Never);
        repository.Verify(r => r.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Force_Prepares_Filter_Once_Across_Batches() {
        const string filter = "age >= 20";
        var tree = Mock.Of<IExpressionTree>();
        var compiler = new Mock<IExpressionCompiler>(MockBehavior.Strict);
        compiler.Setup(value => value.Parse(filter)).Returns(tree);
        compiler.Setup(value => value.Compile<ParentTrashStudent, bool>(tree, null))
                .Returns((Expression<Func<ParentTrashStudent, bool>>)(row => row.Age >= 20));

        var initial = new Mock<IRepository<ParentTrashStudent>>();
        initial.As<IExpressionPredicateProvider<ParentTrashStudent>>()
               .Setup(provider => provider.Prepare(It.IsAny<Expression<Func<ParentTrashStudent, bool>>>(), null))
               .Returns((Expression<Func<ParentTrashStudent, bool>> predicate, Expression<Func<ParentTrashStudent, ParentTrashStudent>>? _) => predicate);
        initial.Setup(repository => repository.LongCountAsync(
                    It.IsAny<Func<IQueryable<ParentTrashStudent>, IQueryable<ParentTrashStudent>>>(),
                    It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
               .Returns(new ValueTask<long>(1));

        var batchCalls = 0;
        var batch = new Mock<IRepository<ParentTrashStudent>>(MockBehavior.Strict);
        batch.As<IExpressionPredicateProvider<ParentTrashStudent>>();
        batch.Setup(repository => repository.ListAsync(
                It.IsAny<Func<IQueryable<ParentTrashStudent>, IQueryable<ParentTrashStudent>>>(),
                It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
             .Returns((Func<IQueryable<ParentTrashStudent>, IQueryable<ParentTrashStudent>> _, CancellationToken _, QueryOptions _) =>
                 ++batchCalls == 1
                     ? new[] { new ParentTrashStudent { CanonicalName = "schools/one/students/a" } }.ToAsyncEnumerable()
                     : AsyncEnumerable.Empty<ParentTrashStudent>());
        var unit = new Mock<IUnitOfWork>(MockBehavior.Strict);
        unit.Setup(value => value.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        unit.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
        batch.Setup(repository => repository.Begin(It.IsAny<System.Data.IsolationLevel?>())).Returns(unit.Object);

        var mutation = new Mock<IResourceMutation<ParentTrashStudent>>(MockBehavior.Strict);
        mutation.Setup(m => m.GetIsolationLevel(Operations.Purge)).Returns((System.Data.IsolationLevel?)null);
        mutation.Setup(m => m.DeleteAsync(It.IsAny<ParentTrashStudent>(), unit.Object, Operations.Purge, It.IsAny<CancellationToken>()))
                .ReturnsAsync(MutationResult.Applied);

        using var services = new ServiceCollection()
                            .AddSchemataJsonSerializer(_ => { })
                            .AddKeyedSingleton<IExpressionCompiler>("test", compiler.Object)
                            .AddKeyedSingleton("test", new ExpressionLanguageDescriptor("test", FilteringMode.Strict, 0))
                            .Configure<SchemataResourceOptions>(options => options.Expressions.Enable("test"))
                            .AddSingleton(batch.Object)
                            .AddSingleton(mutation.Object)
                            .BuildServiceProvider();
        var job = new PurgeJob<ParentTrashStudent>(initial.Object);

        await job.ExecuteAsync(new() {
            ArgsJson = "{\"filter\":\"age >= 20\",\"language\":\"test\",\"force\":true,\"parent\":\"schools/one\"}",
        }, new(services), CancellationToken.None);

        initial.As<IExpressionPredicateProvider<ParentTrashStudent>>().Verify(
            provider => provider.Prepare(It.IsAny<Expression<Func<ParentTrashStudent, bool>>>(), null), Times.Once);
        batch.As<IExpressionPredicateProvider<ParentTrashStudent>>().Verify(
            provider => provider.Prepare(It.IsAny<Expression<Func<ParentTrashStudent, bool>>>(), null), Times.Never);
    }

    [Fact]
    public async Task PurgeHandler_Throws_FailedPrecondition_When_Scheduler_Is_Absent() {
        var repository = new Mock<IRepository<ParentTrashStudent>>(MockBehavior.Strict);
        await using var services = new ServiceCollection()
            .AddSingleton(repository.Object)
            .BuildServiceProvider();
        var handler = new PurgeHandler<ParentTrashStudent>(services);

        var error = await Assert.ThrowsAsync<FailedPreconditionException>(
            () => handler.HandleAsync(new() { Filter = "*" }, new(services), CancellationToken.None));

        Assert.Equal(412, error.Code);
        var failure = Assert.Single(error.Details!.OfType<PreconditionFailureDetail>());
        var violation = Assert.Single(failure.Violations!);
        Assert.Equal("SCHEDULER", violation.Type);
        repository.VerifyNoOtherCalls();
    }

    private static ParentTrashStudent Entity(string school, string name) {
        return new() {
            School = school,
            Name = name,
            CanonicalName = $"schools/{school}/students/{name}",
            DeleteTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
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
