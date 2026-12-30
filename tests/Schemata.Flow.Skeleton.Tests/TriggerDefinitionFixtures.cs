using System.Collections.Generic;
using System.Threading.Tasks;
using Schemata.Flow.Skeleton.Builders;
using Schemata.Flow.Skeleton.Models;

namespace Schemata.Flow.Skeleton.Tests;

internal sealed class ApprovalProcess : ProcessDefinition
{
    public ApprovalProcess() {
        this.Start().Go(Review);
        this.During(Review).Await(
            this.On(Approved).Go(Ship),
            this.On(Rejected).Go(Refund));
        this.During(Ship).End();
        this.During(Refund).End();
    }

    public UserTask Review { get; init; } = null!;

    public UserTask Ship { get; init; } = null!;

    public UserTask Refund { get; init; } = null!;

    public Message Approved { get; init; } = null!;

    public Message Rejected { get; init; } = null!;
}

internal sealed class LateAwaitEdgeProcess : ProcessDefinition
{
    public LateAwaitEdgeProcess(List<string> log) {
        this.During(Target)
            .OnEnter((_, ct) => {
                ct.ThrowIfCancellationRequested();
                log.Add("enter");
                return ValueTask.CompletedTask;
            })
            .End();
        this.During(Waiting).Await(this.On(Go).Go(Target));
        this.Start().Go(Waiting);
    }

    public UserTask Waiting { get; init; } = null!;
    public UserTask Target  { get; init; } = null!;
    public Message  Go      { get; init; } = null!;
}

internal sealed class EarlyAwaitEdgeProcess : ProcessDefinition
{
    public EarlyAwaitEdgeProcess(List<string> log) {
        this.During(Waiting).Await(this.On(Go).Go(Target));
        this.During(Target)
            .OnEnter((_, ct) => {
                ct.ThrowIfCancellationRequested();
                log.Add("enter");
                return ValueTask.CompletedTask;
            })
            .End();
        this.Start().Go(Waiting);
    }

    public UserTask Waiting { get; init; } = null!;
    public UserTask Target  { get; init; } = null!;
    public Message  Go      { get; init; } = null!;
}

internal sealed class EndEnterProcess : ProcessDefinition
{
    public EndEnterProcess(List<string> log) {
        this.During(Finish).OnEnter((_, ct) => {
            ct.ThrowIfCancellationRequested();
            log.Add("end");
            return ValueTask.CompletedTask;
        });
        this.Start().Go(Work);
        this.During(Work).End(Finish);
    }

    public UserTask Work   { get; init; } = null!;
    public EndEvent Finish { get; init; } = null!;
}

internal sealed class CatchEnterProcess : ProcessDefinition
{
    public CatchEnterProcess(List<string> log) {
        this.Start().Go(New);
        this.During(New).Await(this.On(Pay).OnEnter((_, ct) => {
            ct.ThrowIfCancellationRequested();
            log.Add("catch");
            return ValueTask.CompletedTask;
        }).Go(Done));
        this.During(Done).End();
    }

    public NoneTask New  { get; init; } = null!;
    public NoneTask Done { get; init; } = null!;
    public Message  Pay  { get; init; } = null!;
}
