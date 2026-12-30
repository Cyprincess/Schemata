using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions.Errors;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Tests.Shared;
using Xunit;

namespace Schemata.Flow.Skeleton.Tests;

public sealed class FlowTaskInvocationShould
{
    private const string ProcessName = "processes/p1";
    private const string TokenName = "processes/p1/tokens/current";
    private const string RequestId = "processes/p1/tokens/current/effects/0";

    [Fact]
    public async Task Derive_Stable_And_Sequential_Request_Ids_Without_A_Recorder() {
        var context = Execution();
        var ids = new List<string?>();
        var task = Work((work, _) => { ids.Add(work.RequestId); return ValueTask.CompletedTask; });
        var token = Token();

        await InvokeAsync(task, token, context);
        await InvokeAsync(task, token, context);
        await InvokeAsync(task, Token(), context);

        Assert.Equal([RequestId, "processes/p1/tokens/current/effects/1", RequestId], ids);
    }

    [Fact]
    public async Task Record_Intent_Before_The_Body_And_Settle_Only_After_It_Completes() {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = Recorder();
        var context = Execution(recorder.Object);
        recorder.Setup(value => value.RecordCompletionAsync(RequestId, context.UnitOfWork, CancellationToken.None))
                .Returns(ValueTask.CompletedTask);
        var task = Work(async (work, _) => {
            recorder.Verify(value => value.RecordIntentAsync(
                It.Is<FlowEffectIntent>(intent => intent.RequestId == RequestId && intent.Process == ProcessName
                    && intent.Token == TokenName && intent.Task == "charge" && intent.State == FlowEffectState.Recorded),
                context.UnitOfWork, CancellationToken.None), Times.Once);
            Assert.Equal(RequestId, work.RequestId);
            started.SetResult();
            await release.Task;
        });

        var pending = InvokeAsync(task, Token(), context);
        try {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            recorder.Verify(value => value.RecordCompletionAsync(It.IsAny<string>(), It.IsAny<IUnitOfWork>(), It.IsAny<CancellationToken>()), Times.Never);
        } finally {
            release.TrySetResult();
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }

        recorder.Verify(value => value.RecordCompletionAsync(RequestId, context.UnitOfWork, CancellationToken.None), Times.Once);
    }

    [Theory]
    [InlineData(FlowEffectState.Completed, false)]
    [InlineData(FlowEffectState.Recorded, true)]
    [InlineData(FlowEffectState.OutcomeUnknown, false)]
    public async Task Do_Not_Replay_A_Completed_Unknown_Or_Previously_Recorded_Effect(FlowEffectState state, bool existing) {
        var recorder = Recorder(state, existing);
        var task = Work(static (_, _) => throw new InvalidOperationException("The effect must not run again."));

        var execution = InvokeAsync(task, Token(), Execution(recorder.Object));
        if (state == FlowEffectState.Completed) {
            await execution;
        } else {
            var error = await Assert.ThrowsAsync<FlowEffectOutcomeUnknownException>(() => execution);
            var info = Assert.Single(error.Details!.OfType<ErrorInfoDetail>());
            Assert.Equal(FlowConstants.ErrorReasons.FlowEffectOutcomeUnknown, info.Reason);
            Assert.Equal(RequestId, info.Metadata!["request"]);
        }
        recorder.Verify(value => value.RecordIntentAsync(
            It.Is<FlowEffectIntent>(intent => intent.RequestId == RequestId), It.IsAny<IUnitOfWork>(), CancellationToken.None), Times.Once);
        recorder.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Settle_The_Reported_Unknown_Outcome_Without_Marking_It_Completed() {
        var recorder = Recorder();
        var report = new List<string>();
        recorder.Setup(value => value.RecordOutcomeUnknownAsync(RequestId, CancellationToken.None))
                .Callback(() => report.Add("unknown"))
                .Returns(ValueTask.CompletedTask);
        var task = Work((work, _) => {
            report.Add(work.RequestId!);
            work.ReportOutcomeUnknown();
            return ValueTask.CompletedTask;
        });

        var error = await Assert.ThrowsAsync<FlowEffectOutcomeUnknownException>(
            () => InvokeAsync(task, Token(), Execution(recorder.Object)));

        Assert.Equal([RequestId, "unknown"], report);
        Assert.Equal(FlowConstants.ErrorReasons.FlowEffectOutcomeUnknown,
            Assert.Single(error.Details!.OfType<ErrorInfoDetail>()).Reason);
        recorder.Verify(value => value.RecordCompletionAsync(It.IsAny<string>(), It.IsAny<IUnitOfWork>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Leave_The_Claim_Unsettled_When_The_Body_Throws() {
        var recorder = Recorder();
        var failure = new InvalidOperationException("The external call failed.");
        var task = Work((_, _) => throw failure);

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(
            () => InvokeAsync(task, Token(), Execution(recorder.Object))));

        recorder.Verify(value => value.RecordIntentAsync(
            It.Is<FlowEffectIntent>(intent => intent.RequestId == RequestId), It.IsAny<IUnitOfWork>(), CancellationToken.None), Times.Once);
        recorder.VerifyNoOtherCalls();
    }

    private static FlowExecutionContext Execution(IFlowEffectRecorder? recorder = null) {
        var services = new Mock<IServiceProvider>();
        services.Setup(value => value.GetService(typeof(IFlowEffectRecorder))).Returns(recorder);
        return FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), services.Object);
    }

    private static Task InvokeAsync(ProcedureTask task, SchemataProcessToken token, FlowExecutionContext context) =>
        FlowTaskInvocation.InvokeAsync(task, new(), new() { CanonicalName = ProcessName }, token, context, null, CancellationToken.None).AsTask();

    private static SchemataProcessToken Token() => new() { CanonicalName = TokenName };

    private static ProcedureTask Work(Func<FlowTaskContext, CancellationToken, ValueTask> body) => new() { Name = "charge", Body = body };

    private static Mock<IFlowEffectRecorder> Recorder(FlowEffectState state = FlowEffectState.Recorded, bool existing = false) {
        var recorder = new Mock<IFlowEffectRecorder>(MockBehavior.Strict);
        recorder.Setup(value => value.RecordIntentAsync(It.IsAny<FlowEffectIntent>(), It.IsAny<IUnitOfWork>(), CancellationToken.None))
                .Returns((FlowEffectIntent intent, IUnitOfWork _, CancellationToken _) => ValueTask.FromResult(new FlowEffectIntent {
                    RequestId = intent.RequestId, Process = intent.Process, Token = intent.Token,
                    Task = intent.Task, State = state, IsExisting = existing,
                }));
        return recorder;
    }
}
