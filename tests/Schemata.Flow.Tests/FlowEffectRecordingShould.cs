using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Builders;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Flow.StateMachine;
using Xunit;

namespace Schemata.Flow.Tests;

public class FlowEffectRecordingShould
{
    [Fact]
    public async Task Forward_Stable_Request_Id_To_Task_Body() {
        string?  observed   = null;
        var      definition = new EffectProcess(context => { observed = context.RequestId; return ValueTask.CompletedTask; });
        var      engine     = new StateMachineEngine();
        var      process    = NewProcess();

        var started = await engine.StartAsync(definition, process, Context());

        Assert.NotNull(observed);
        Assert.StartsWith($"processes/p1/tokens/", observed);
        Assert.EndsWith("/effects/0", observed);
        Assert.Equal(definition.Work.Name, started.Tokens[0].StateName);
    }

    [Fact]
    public async Task Derive_Distinct_Request_Ids_For_Successive_Effects() {
        var ids        = new List<string?>();
        var definition = new TwoEffectProcess(
            context => ids.Add(context.RequestId),
            context => ids.Add(context.RequestId));
        var engine  = new StateMachineEngine();
        var process = NewProcess();
        var context = Context();

        var started  = await engine.StartAsync(definition, process, context);
        var advanced = await engine.AdvanceAsync(definition, process, started.Tokens, context);

        Assert.Equal(2, ids.Count);
        Assert.All(ids, id => Assert.NotNull(id));
        Assert.Equal(2, ids.Distinct().Count());
        Assert.EndsWith("/effects/0", ids[0]);
        Assert.EndsWith("/effects/1", ids[1]);
        Assert.Equal(definition.Second.Name, advanced.Tokens[0].StateName);
    }

    [Fact]
    public async Task Record_Intent_And_Completion_Around_Body() {
        var calls   = new List<string>();
        var intents = new List<FlowEffectIntent>();
        var recorder = Recorder(intents, calls);
        var definition = new EffectProcess(context => {
            calls.Add($"body:{context.RequestId}");
            return ValueTask.CompletedTask;
        });

        var engine  = new StateMachineEngine();
        var process = NewProcess();

        await engine.StartAsync(definition, process, Context(recorder));

        var intent = Assert.Single(intents);
        Assert.Equal($"intent:{intent.RequestId}", calls[0]);
        Assert.Equal($"body:{intent.RequestId}", calls[1]);
        Assert.Equal($"completion:{intent.RequestId}", calls[2]);
        Assert.Equal("processes/p1", intent.Process);
        Assert.Equal("Enter_Work", intent.Task);
        Assert.StartsWith("processes/p1/tokens/", intent.Token);
        Assert.Equal(FlowEffectState.Recorded, intent.State);
    }

    [Fact]
    public async Task Skip_Body_When_Intent_Already_Completed() {
        var intents = new List<FlowEffectIntent>();
        var recorder = new Mock<IFlowEffectRecorder>();
        recorder.Setup(r => r.CountIntentsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(1L);
        recorder.Setup(r => r.RecordIntentAsync(It.IsAny<FlowEffectIntent>(), It.IsAny<IUnitOfWork>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((FlowEffectIntent intent, IUnitOfWork _, CancellationToken _) => {
                    intents.Add(intent);
                    return new FlowEffectIntent {
                        RequestId = intent.RequestId,
                        Process   = intent.Process,
                        Token     = intent.Token,
                        Task      = intent.Task,
                        State     = FlowEffectState.Completed,
                    };
                });

        var invoked    = false;
        var definition = new EffectProcess(_ => { invoked = true; return ValueTask.CompletedTask; });
        var engine     = new StateMachineEngine();
        var process    = NewProcess();

        var started = await engine.StartAsync(definition, process, Context(recorder));

        Assert.False(invoked);
        Assert.Equal(definition.Work.Name, started.Tokens[0].StateName);
        recorder.Verify(
            r => r.RecordCompletionAsync(It.IsAny<string>(), It.IsAny<IUnitOfWork>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Resurface_Outcome_Unknown_When_Intent_Recorded_Unknown() {
        var recorder = new Mock<IFlowEffectRecorder>();
        recorder.Setup(r => r.RecordIntentAsync(It.IsAny<FlowEffectIntent>(), It.IsAny<IUnitOfWork>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((FlowEffectIntent intent, IUnitOfWork _, CancellationToken _) => new FlowEffectIntent {
                    RequestId = intent.RequestId,
                    Process   = intent.Process,
                    Token     = intent.Token,
                    Task      = intent.Task,
                    State     = FlowEffectState.OutcomeUnknown,
                });

        var invoked    = false;
        var definition = new EffectProcess(_ => { invoked = true; return ValueTask.CompletedTask; });
        var engine     = new StateMachineEngine();

        await Assert.ThrowsAsync<FlowEffectOutcomeUnknownException>(
            () => engine.StartAsync(definition, NewProcess(), Context(recorder)).AsTask());

        Assert.False(invoked);
    }

    [Fact]
    public async Task Resurface_Outcome_Unknown_When_Intent_Already_Recorded_From_Prior_Attempt() {
        var existing = new SchemataFlowEffectIntent {
            RequestId = "processes/p1/tokens/ignored/effects/0",
            Process   = "processes/p1",
            Token     = "processes/p1/tokens/ignored",
            Task      = "Enter_Work",
            State     = FlowEffectState.Recorded,
        };
        var repository = new Mock<IRepository<SchemataFlowEffectIntent>>();
        repository.Setup(r => r.FirstOrDefaultAsync(
                          It.IsAny<System.Func<IQueryable<SchemataFlowEffectIntent>, IQueryable<SchemataFlowEffectIntent>>>(),
                          It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .ReturnsAsync(existing);

        var services = new ServiceCollection();
        services.AddScoped(_ => repository.Object);
        services.AddScoped(_ => Mock.Of<IResourceMutation<SchemataFlowEffectIntent>>());
        services.AddScoped<IFlowEffectRecorder, RepositoryFlowEffectRecorder>();
        await using var provider = services.BuildServiceProvider();

        var invoked    = false;
        var definition = new EffectProcess(_ => { invoked = true; return ValueTask.CompletedTask; });
        var engine     = new StateMachineEngine();
        var context    = FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), provider);

        await Assert.ThrowsAsync<FlowEffectOutcomeUnknownException>(
            () => engine.StartAsync(definition, NewProcess(), context).AsTask());

        Assert.False(invoked);
    }

    [Fact]
    public async Task Surface_Outcome_Unknown_Report_Through_Process_Failure_Path() {
        var calls   = new List<string>();
        var intents = new List<FlowEffectIntent>();
        var recorder = Recorder(intents, calls);
        var definition = new EffectProcess(context => {
            calls.Add($"body:{context.RequestId}");
            context.ReportOutcomeUnknown();
            return ValueTask.CompletedTask;
        });

        var engine = new StateMachineEngine();

        var exception = await Assert.ThrowsAsync<FlowEffectOutcomeUnknownException>(
            () => engine.StartAsync(definition, NewProcess(), Context(recorder)).AsTask());

        var intent = Assert.Single(intents);
        Assert.Equal($"intent:{intent.RequestId}", calls[0]);
        Assert.Equal($"body:{intent.RequestId}", calls[1]);
        Assert.Equal($"unknown:{intent.RequestId}", calls[2]);
        recorder.Verify(
            r => r.RecordCompletionAsync(It.IsAny<string>(), It.IsAny<IUnitOfWork>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Equal(FlowConstants.ErrorReasons.FlowEffectOutcomeUnknown, exception.Details?.OfType<Schemata.Abstractions.Errors.ErrorInfoDetail>().FirstOrDefault()?.Reason);
    }

    [Fact]
    public async Task Not_Record_Completion_When_Body_Throws() {
        var calls   = new List<string>();
        var intents = new List<FlowEffectIntent>();
        var recorder = Recorder(intents, calls);
        var definition = new EffectProcess(_ => throw new InvalidOperationException("body boom"));

        var engine = new StateMachineEngine();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => engine.StartAsync(definition, NewProcess(), Context(recorder)).AsTask());

        Assert.Single(intents);
        Assert.DoesNotContain(calls, c => c.StartsWith("completion:", StringComparison.Ordinal));
        Assert.DoesNotContain(calls, c => c.StartsWith("unknown:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Run_Without_Recorder_Still_Forwards_Request_Id() {
        string?  observed   = null;
        var      definition = new EffectProcess(context => { observed = context.RequestId; return ValueTask.CompletedTask; });
        var      engine     = new StateMachineEngine();

        var started = await engine.StartAsync(definition, NewProcess(), Context());

        Assert.NotNull(observed);
        Assert.Equal("Active", started.Tokens[0].State);
    }

    [Fact]
    public async Task Propagate_Post_Commit_Settlement_Failure_Without_Rolling_Back_Committed_Unit_Of_Work() {
        var unit = new Mock<IUnitOfWork<FakeSqliteContext>>();
        unit.Setup(u => u.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        unit.Setup(u => u.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var provider = PersistenceProvider(unit.Object, "settlement flush boom");
        await using (provider) {
            var persistence = new ProcessPersistence();
            var definition  = new EffectProcess(_ => ValueTask.CompletedTask);
            var engine      = new StateMachineEngine();

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => persistence.ExecuteAsync(
                provider,
                async (scope, ct) => {
                    var context = FlowTestCreation.Context(scope.UnitOfWork, provider);
                    await engine.StartAsync(definition, NewProcess(), context, ct);
                },
                CancellationToken.None));

            Assert.Equal("settlement flush boom", error.Message);
            unit.Verify(u => u.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
            unit.Verify(u => u.RollbackAsync(It.IsAny<CancellationToken>()), Times.Never);
            unit.VerifyGet(u => u.Context, Times.Never);
        }
    }

    [Fact]
    public async Task Preserve_Both_Failures_When_Rollback_Path_Settlement_Flush_Throws() {
        var unit = new Mock<IUnitOfWork<FakeSqliteContext>>();
        unit.Setup(u => u.RollbackAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        unit.Setup(u => u.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var provider = PersistenceProvider(unit.Object, "rollback settlement boom");
        await using (provider) {
            var persistence = new ProcessPersistence();
            var definition = new EffectProcess(context => {
                context.ReportOutcomeUnknown();
                return ValueTask.CompletedTask;
            });
            var engine = new StateMachineEngine();

            var error = await Assert.ThrowsAsync<AggregateException>(() => persistence.ExecuteAsync(
                provider,
                async (scope, ct) => {
                    var context = FlowTestCreation.Context(scope.UnitOfWork, provider);
                    await engine.StartAsync(definition, NewProcess(), context, ct);
                },
                CancellationToken.None));

            Assert.Equal(2, error.InnerExceptions.Count);
            Assert.IsType<FlowEffectOutcomeUnknownException>(error.InnerExceptions[0]);
            Assert.IsType<InvalidOperationException>(error.InnerExceptions[1]);
            unit.Verify(u => u.RollbackAsync(It.IsAny<CancellationToken>()), Times.Once);
            unit.VerifyGet(u => u.Context, Times.Never);
        }
    }

    private static ServiceProvider PersistenceProvider(IUnitOfWork unitOfWork, string updateFailureMessage) {
        var rows = new List<SchemataFlowEffectIntent>();
        var intents = new Mock<IRepository<SchemataFlowEffectIntent>>();
        intents.Setup(r => r.FirstOrDefaultAsync(
                          It.IsAny<Func<IQueryable<SchemataFlowEffectIntent>, IQueryable<SchemataFlowEffectIntent>>>(),
                          It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
               .Returns((Func<IQueryable<SchemataFlowEffectIntent>, IQueryable<SchemataFlowEffectIntent>> predicate,
                         CancellationToken _, QueryOptions _) => new ValueTask<SchemataFlowEffectIntent?>(
                             predicate(rows.AsQueryable()).FirstOrDefault()));

        var mutation = new Mock<IResourceMutation<SchemataFlowEffectIntent>>();
        mutation.Setup(m => m.CreateAsync(
                        It.IsAny<SchemataFlowEffectIntent>(), null, It.IsAny<CancellationToken>()))
                .Callback((SchemataFlowEffectIntent row, IUnitOfWork? _, CancellationToken _) => rows.Add(row))
                .ReturnsAsync(MutationResult.Applied);
        mutation.Setup(m => m.UpdateAsync(
                        It.IsAny<SchemataFlowEffectIntent>(), null, Schemata.Abstractions.Entities.Operations.Update,
                        It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException(updateFailureMessage));

        var processes = new Mock<IRepository<SchemataProcess>>();
        processes.Setup(r => r.Begin(It.IsAny<System.Data.IsolationLevel?>())).Returns(unitOfWork);

        var services = new ServiceCollection();
        services.AddSingleton(processes.Object);
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessToken>>());
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessTransition>>());
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessSource>>());
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessCompensation>>());
        services.AddScoped(_ => new FakeSqliteContext());
        services.AddScoped(_ => intents.Object);
        services.AddScoped(_ => mutation.Object);
        services.AddScoped<IFlowEffectRecorder, RepositoryFlowEffectRecorder>();
        return services.BuildServiceProvider();
    }

    public sealed class FakeSqliteContext
    {
        public FakeDatabase Database { get; } = new();

        public sealed class FakeDatabase
        {
            public string ProviderName => "Microsoft.EntityFrameworkCore.Sqlite";
        }
    }

    private static Mock<IFlowEffectRecorder> Recorder(List<FlowEffectIntent> intents, List<string> calls) {
        var recorder = new Mock<IFlowEffectRecorder>();
        recorder.Setup(r => r.CountIntentsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(0L);
        recorder.Setup(r => r.RecordIntentAsync(It.IsAny<FlowEffectIntent>(), It.IsAny<IUnitOfWork>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((FlowEffectIntent intent, IUnitOfWork _, CancellationToken _) => {
                    calls.Add($"intent:{intent.RequestId}");
                    intents.Add(intent);
                    return intent;
                });
        recorder.Setup(r => r.RecordCompletionAsync(It.IsAny<string>(), It.IsAny<IUnitOfWork>(), It.IsAny<CancellationToken>()))
                .Callback((string id, IUnitOfWork _, CancellationToken _) => calls.Add($"completion:{id}"))
                .Returns(ValueTask.CompletedTask);
        recorder.Setup(r => r.RecordOutcomeUnknownAsync(It.IsAny<string>(), It.IsAny<IUnitOfWork>(), It.IsAny<CancellationToken>()))
                .Callback((string id, IUnitOfWork _, CancellationToken _) => calls.Add($"unknown:{id}"))
                .Returns(ValueTask.CompletedTask);
        return recorder;
    }

    private static FlowExecutionContext Context(Mock<IFlowEffectRecorder>? recorder = null) {
        var services = new ServiceCollection();
        if (recorder is not null) {
            services.AddSingleton(recorder.Object);
        }

        return FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), services.BuildServiceProvider());
    }

    private static SchemataProcess NewProcess() {
        return new() { Name = "p1", CanonicalName = "processes/p1", DefinitionName = "effect-process" };
    }

    private sealed class EffectProcess : ProcessDefinition
    {
        public EffectProcess(Func<FlowTaskContext, ValueTask> body) {
            this.Start().Go(Work);
            this.During(Work).OnEnter((context, _) => body(context)).End();
        }

        public NoneTask Work { get; init; } = null!;
    }

    private sealed class TwoEffectProcess : ProcessDefinition
    {
        public TwoEffectProcess(Action<FlowTaskContext> first, Action<FlowTaskContext> second) {
            this.Start().Go(First);
            this.During(First).OnEnter((context, _) => { first(context); return ValueTask.CompletedTask; }).Go(Second);
            this.During(Second).OnEnter((context, _) => { second(context); return ValueTask.CompletedTask; }).End();
        }

        public NoneTask First  { get; init; } = null!;
        public NoneTask Second { get; init; } = null!;
    }
}
