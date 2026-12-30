using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Moq;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Event.Foundation.Entities;
using Schemata.Event.Skeleton;
using Schemata.Flow.Event.Handlers;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;
using SystemTask = System.Threading.Tasks.Task;

namespace Schemata.Flow.Event.Tests;

public class FlowEventCatchHandlerShould
{
    [Fact]
    public async SystemTask AddsSubscription_WhenEnteringMessageCatch() {
        var rows = new List<SchemataEventSubscription>();
        var services = Provider(Repository(rows).Object, Mutation(rows).Object);
        var advisor = new FlowEventCatchHandler();

        var (definition, process) = MessageCatchSetup();

        await advisor.ArmAsync(Context(services, process, definition, "catch-msg"));

        var row = Assert.Single(rows);
        Assert.Equal("flow:processes/p1:catch-msg:processes/p1/tokens/t1", row.SubscriptionId);
        Assert.Equal(FlowConstants.EventSubscriptions.Kind, row.Kind);
        Assert.Equal("catch-msg", row.Element);
        Assert.Equal("payment", row.EventType);
        Assert.Equal("processes/p1", row.Target);
        Assert.Equal("processes/p1/tokens/t1", row.Token);
        Assert.NotNull(row.CorrelationFilter);
        Assert.Equal("processes/p1", row.CorrelationFilter[FlowConstants.EventSubscriptions.ProcessKey]);
        Assert.Equal("processes/p1/tokens/t1", row.CorrelationFilter[FlowConstants.EventSubscriptions.TokenKey]);
        Assert.Equal(2, row.CorrelationFilter.Count);
    }

    [Fact]
    public async SystemTask AddsSubscription_WithEmptyCorrelationFilter_WhenEnteringSignalCatch() {
        var rows = new List<SchemataEventSubscription>();
        var services = Provider(Repository(rows).Object, Mutation(rows).Object);
        var advisor = new FlowEventCatchHandler();

        var definition = new ProcessDefinition();
        definition.Elements.Add(new FlowEvent {
            Name       = "catch-sig",
            Position   = EventPosition.IntermediateCatch,
            Definition = new Signal { Name = "shutdown" },
        });
        var process = new SchemataProcess { CanonicalName = "processes/p1" };

        await advisor.ArmAsync(Context(services, process, definition, "catch-sig"));

        var row = Assert.Single(rows);
        Assert.Equal(FlowConstants.EventSubscriptions.Kind, row.Kind);
        Assert.Equal("catch-sig", row.Element);
        Assert.Null(row.Token);
        Assert.NotNull(row.CorrelationFilter);
        Assert.Empty(row.CorrelationFilter);
        Assert.Equal("shutdown", row.EventType);
    }

    [Fact]
    public async SystemTask RemovesOldSubscription_WhenProcessReachesTerminalState() {
        var rows = new List<SchemataEventSubscription> {
            new() {
                SubscriptionId    = "flow:processes/p1:catch-msg:processes/p1/tokens/t1",
                Kind              = FlowConstants.EventSubscriptions.Kind,
                Element           = "catch-msg",
                Token             = "processes/p1/tokens/t1",
                EventType         = "payment",
                CorrelationFilter = new() { [FlowConstants.EventSubscriptions.ProcessKey] = "processes/p1", [FlowConstants.EventSubscriptions.TokenKey] = "processes/p1/tokens/t1" },
                Target            = "processes/p1",
            },
        };
        var services = Provider(Repository(rows).Object, Mutation(rows).Object);
        var advisor = new FlowEventCatchHandler();

        var (definition, process) = MessageCatchSetup();
        process.State             = "Completed";

        await advisor.ArmAsync(Context(services, process, definition, null, "catch-msg"));

        Assert.Empty(rows);
    }

    [Fact]
    public async SystemTask UpsertsSubscription_WhenReenteringWithDifferentMetadata() {
        var rows = new List<SchemataEventSubscription> {
            new() {
                SubscriptionId    = "flow:processes/p1:catch-msg:processes/p1/tokens/t1",
                Kind              = "stale-kind",
                Element           = "stale-element",
                Token             = "processes/p1/tokens/t1",
                EventType         = "stale-event",
                CorrelationFilter = new() { ["stale"] = "value" },
                Target            = "stale-target",
            },
        };
        var services = Provider(Repository(rows).Object, Mutation(rows).Object);
        var advisor = new FlowEventCatchHandler();

        var (definition, process) = MessageCatchSetup();

        await advisor.ArmAsync(Context(services, process, definition, "catch-msg"));

        var row = Assert.Single(rows);
        Assert.Equal(FlowConstants.EventSubscriptions.Kind, row.Kind);
        Assert.Equal("catch-msg", row.Element);
        Assert.Equal("payment", row.EventType);
        Assert.Equal("processes/p1", row.Target);
        Assert.Equal("processes/p1/tokens/t1", row.Token);
        Assert.NotNull(row.CorrelationFilter);
        Assert.Equal("processes/p1", row.CorrelationFilter[FlowConstants.EventSubscriptions.ProcessKey]);
        Assert.Equal("processes/p1/tokens/t1", row.CorrelationFilter[FlowConstants.EventSubscriptions.TokenKey]);
        Assert.Equal(2, row.CorrelationFilter.Count);
    }

    [Fact]
    public async SystemTask AddsSubscription_ForMessageCatchNestedInSubProcess() {
        var rows = new List<SchemataEventSubscription>();
        var services = Provider(Repository(rows).Object, Mutation(rows).Object);
        var advisor = new FlowEventCatchHandler();

        var catchEvent = new FlowEvent {
            Name       = "payment-catch",
            Position   = EventPosition.IntermediateCatch,
            Definition = new Message { Name = "payment" },
        };
        var nested = new EmbeddedSubProcess { Name = "subprocess" };
        nested.Children.Add(catchEvent);
        var definition = new ProcessDefinition();
        definition.Elements.Add(nested);
        var process = new SchemataProcess { CanonicalName = "processes/p1" };

        await advisor.ArmAsync(Context(services, process, definition, "payment-catch"));

        var row = Assert.Single(rows);
        Assert.Equal("processes/p1/tokens/t1", row.Token);
        Assert.Equal("flow:processes/p1:payment-catch:processes/p1/tokens/t1", row.SubscriptionId);
        Assert.NotNull(row.CorrelationFilter);
        Assert.Equal("processes/p1", row.CorrelationFilter[FlowConstants.EventSubscriptions.ProcessKey]);
        Assert.Equal("processes/p1/tokens/t1", row.CorrelationFilter[FlowConstants.EventSubscriptions.TokenKey]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async SystemTask AddsSubscriptionPerBranch_WhenEnteringEventBasedGateway(bool embedded) {
        var rows = new List<SchemataEventSubscription>();
        var services = Provider(Repository(rows).Object, Mutation(rows).Object);
        var advisor = new FlowEventCatchHandler();

        var pay = new FlowEvent {
            Name       = "catch-pay",
            Position   = EventPosition.IntermediateCatch,
            Definition = new Message { Name = "payment" },
        };
        var shutdown = new FlowEvent {
            Name       = "catch-sig",
            Position   = EventPosition.IntermediateCatch,
            Definition = new Signal { Name = "shutdown" },
        };
        var gateway = new EventBasedGateway { Name = "gw" };

        var definition = new ProcessDefinition();
        if (embedded) {
            var subprocess = new EmbeddedSubProcess { Name = "embedded" };
            subprocess.Children.Add(gateway);
            subprocess.Children.Add(pay);
            subprocess.Children.Add(shutdown);
            subprocess.ChildFlows.Add(new() { Source = gateway, Target = pay });
            subprocess.ChildFlows.Add(new() { Source = gateway, Target = shutdown });
            definition.Elements.Add(subprocess);
        } else {
            definition.Elements.Add(gateway);
            definition.Elements.Add(pay);
            definition.Elements.Add(shutdown);
            definition.Flows.Add(new() { Source = gateway, Target = pay });
            definition.Flows.Add(new() { Source = gateway, Target = shutdown });
        }

        var process = new SchemataProcess { CanonicalName = "processes/p1" };

        await advisor.ArmAsync(Context(services, process, definition, "gw"));

        var payRow = Assert.Single(rows, r => r.SubscriptionId == "flow:processes/p1:catch-pay:processes/p1/tokens/t1");
        Assert.NotNull(payRow.CorrelationFilter);
        Assert.Equal("processes/p1", payRow.CorrelationFilter[FlowConstants.EventSubscriptions.ProcessKey]);
        Assert.Equal("processes/p1/tokens/t1", payRow.CorrelationFilter[FlowConstants.EventSubscriptions.TokenKey]);

        var sigRow = Assert.Single(rows, r => r.SubscriptionId == "flow:processes/p1:catch-sig:broadcast");
        Assert.NotNull(sigRow.CorrelationFilter);
        Assert.Empty(sigRow.CorrelationFilter);

        await advisor.ArmAsync(Context(services, process, definition, null, "gw"));

        Assert.Empty(rows);
    }

    [Fact]
    public async SystemTask StagesWritesOnTheOuterUnitOfWork_AndDoesNotCommit() {
        var rows       = new List<SchemataEventSubscription>();
        var repository = Repository(rows);
        var mutation   = Mutation(rows);
        var uow        = Mock.Of<IUnitOfWork>();
        var services = Provider(repository.Object, mutation.Object);
        var advisor = new FlowEventCatchHandler();

        var (definition, process) = MessageCatchSetup();
        var context               = Context(services, process, definition, "catch-msg");
        context.UnitOfWork        = uow;

        await advisor.ArmAsync(context);

        repository.Verify(r => r.Join(uow), Times.Once);
        repository.Verify(r => r.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
        mutation.Verify(
            m => m.CreateAsync(It.IsAny<SchemataEventSubscription>(), uow, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(Operations.Create)]
    [InlineData(Operations.Update)]
    [InlineData(Operations.Delete)]
    public async SystemTask Abort_The_Wait_When_The_Subscription_Write_Is_Vetoed(Operations operation) {
        var rows = new List<SchemataEventSubscription>();
        if (operation is not Operations.Create) {
            rows.Add(new() {
                SubscriptionId = "flow:processes/p1:catch-msg:processes/p1/tokens/t1",
                EventType      = "stale-payment",
                Kind           = FlowConstants.EventSubscriptions.Kind,
                Element        = "catch-msg",
                CorrelationFilter = new() { [FlowConstants.EventSubscriptions.ProcessKey] = "processes/p1", [FlowConstants.EventSubscriptions.TokenKey] = "processes/p1/tokens/t1" },
                Target         = "processes/p1",
                Token          = "processes/p1/tokens/t1",
            });
        }

        var mutation = Mutation(rows);
        var uow = Mock.Of<IUnitOfWork>();
        switch (operation) {
            case Operations.Create:
                mutation.Setup(m => m.CreateAsync(It.IsAny<SchemataEventSubscription>(), uow, It.IsAny<CancellationToken>()))
                        .ReturnsAsync(MutationResult.NoWrite);
                break;
            case Operations.Update:
                mutation.Setup(m => m.UpdateAsync(It.IsAny<SchemataEventSubscription>(), uow, Operations.Update, It.IsAny<CancellationToken>()))
                        .ReturnsAsync(MutationResult.NoWrite);
                break;
            case Operations.Delete:
                mutation.Setup(m => m.DeleteAsync(It.IsAny<SchemataEventSubscription>(), uow, Operations.Delete, It.IsAny<CancellationToken>()))
                        .ReturnsAsync(MutationResult.NoWrite);
                break;
        }

        var services = Provider(Repository(rows).Object, mutation.Object);
        var (definition, process) = MessageCatchSetup();
        var context = operation == Operations.Delete
            ? Context(services, process, definition, null, "catch-msg")
            : Context(services, process, definition, "catch-msg");
        context.UnitOfWork = uow;
        var handler = new FlowEventCatchHandler();

        await Assert.ThrowsAsync<FailedPreconditionException>(() => handler.ArmAsync(context).AsTask());
        if (operation == Operations.Create) {
            Assert.Empty(rows);
        } else {
            Assert.Equal("stale-payment", Assert.Single(rows).EventType);
        }

        Mock.Get(uow).Verify(x => x.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async SystemTask Keep_An_Identical_Subscription_When_Updates_Are_Blocked() {
        var rows = new List<SchemataEventSubscription> {
            new() {
                SubscriptionId = "flow:processes/p1:catch-msg:processes/p1/tokens/t1",
                EventType      = "payment",
                Kind           = FlowConstants.EventSubscriptions.Kind,
                Element        = "catch-msg",
                CorrelationFilter = new() { [FlowConstants.EventSubscriptions.ProcessKey] = "processes/p1", [FlowConstants.EventSubscriptions.TokenKey] = "processes/p1/tokens/t1" },
                Target         = "processes/p1",
                Token          = "processes/p1/tokens/t1",
            },
        };
        var mutation = Mutation(rows);
        mutation.Setup(m => m.UpdateAsync(It.IsAny<SchemataEventSubscription>(), It.IsAny<IUnitOfWork?>(),
                    It.IsAny<Operations>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("Subscription updates are blocked."));
        var services = Provider(Repository(rows).Object, mutation.Object);
        var (definition, process) = MessageCatchSetup();
        var handler = new FlowEventCatchHandler();

        await handler.ArmAsync(Context(services, process, definition, "catch-msg"));

        Assert.Equal("payment", Assert.Single(rows).EventType);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async SystemTask Honor_The_Mutation_Result_When_A_Staged_Event_Changes(bool vetoed) {
        var rows = new List<SchemataEventSubscription>();
        var mutation = Mutation(rows);
        var repository = Repository([]);
        var services = Provider(repository.Object, mutation.Object);
        var (initial, process) = MessageCatchSetup();
        var (changed, _) = MessageCatchSetup();
        var catchEvent = Assert.IsType<FlowEvent>(Assert.Single(changed.Elements));
        catchEvent.Definition = new Message { Name = "replacement-payment" };
        var arm = Context(services, process, initial, "catch-msg");
        var rearm = Context(services, process, changed, "catch-msg");
        var unitOfWork = arm.UnitOfWork;
        rearm.UnitOfWork = unitOfWork;
        var handler = new FlowEventCatchHandler();

        if (vetoed) {
            mutation.Setup(m => m.UpdateAsync(
                         It.Is<SchemataEventSubscription>(row => row.EventType == "replacement-payment"),
                         unitOfWork, Operations.Update, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(MutationResult.NoWrite);
        }

        await handler.ArmAsync(arm);
        if (vetoed) {
            await Assert.ThrowsAsync<FailedPreconditionException>(() => handler.ArmAsync(rearm).AsTask());
            Assert.Equal("payment", Assert.Single(rows).EventType);
        } else {
            await handler.ArmAsync(rearm);
            Assert.Equal("replacement-payment", Assert.Single(rows).EventType);
        }
    }

    [Fact]
    public async SystemTask Recreate_In_The_Same_Unit_After_A_Staged_Delete() {
        const string id = "flow:processes/p1:catch-msg:processes/p1/tokens/t1";
        var old = new SchemataEventSubscription { SubscriptionId = id, EventType = "payment" };
        var rows = new List<SchemataEventSubscription> { old };
        var mutation = Mutation(rows);
        var services = Provider(Repository([old]).Object, mutation.Object);
        var (definition, process) = MessageCatchSetup();
        var drop = Context(services, process, definition, null, "catch-msg");
        var arm = Context(services, process, definition, "catch-msg");
        arm.UnitOfWork = drop.UnitOfWork;
        var handler = new FlowEventCatchHandler();

        await handler.ArmAsync(drop);
        Assert.Empty(rows);
        await handler.ArmAsync(arm);
        var replacement = Assert.Single(rows);
        Assert.NotSame(old, replacement);
        Assert.Equal(id, replacement.SubscriptionId);
    }

    [Fact]
    public async SystemTask AddsBoundarySubscription_WhenActiveAtHostActivity() {
        var rows = new List<SchemataEventSubscription>();
        var services = Provider(Repository(rows).Object, Mutation(rows).Object);
        var advisor = new FlowEventCatchHandler();

        var (definition, host, boundary) = BoundarySetup(new Message { Name = "payment" });
        var process = new SchemataProcess { CanonicalName = "processes/p1" };

        await advisor.ArmAsync(Context(services, process, definition, null, stateName: host.Name));

        var row = Assert.Single(rows);
        Assert.Equal($"flow:processes/p1:{boundary.Name}:processes/p1/tokens/t1", row.SubscriptionId);
        Assert.Equal("payment", row.EventType);
        Assert.Equal("processes/p1", row.Target);
        Assert.NotNull(row.CorrelationFilter);
        Assert.Equal("processes/p1", row.CorrelationFilter[FlowConstants.EventSubscriptions.ProcessKey]);
        Assert.Equal("processes/p1/tokens/t1", row.CorrelationFilter[FlowConstants.EventSubscriptions.TokenKey]);
    }

    [Fact]
    public async SystemTask AddsBoundarySubscription_WithEmptyFilter_ForSignalCatch() {
        var rows = new List<SchemataEventSubscription>();
        var services = Provider(Repository(rows).Object, Mutation(rows).Object);
        var advisor = new FlowEventCatchHandler();

        var (definition, host, boundary) = BoundarySetup(new Signal { Name = "shutdown" });
        var process = new SchemataProcess { CanonicalName = "processes/p1" };

        await advisor.ArmAsync(Context(services, process, definition, null, stateName: host.Name));

        var row = Assert.Single(rows);
        Assert.Equal($"flow:processes/p1:{boundary.Name}:broadcast", row.SubscriptionId);
        Assert.NotNull(row.CorrelationFilter);
        Assert.Empty(row.CorrelationFilter);
    }

    [Fact]
    public async SystemTask RemovesBoundarySubscription_WhenTokenLeavesHostActivity() {
        var rows = new List<SchemataEventSubscription> {
            new() {
                SubscriptionId    = "flow:processes/p1:Catch_work_payment:processes/p1/tokens/t1",
                Kind              = FlowConstants.EventSubscriptions.Kind,
                Element           = "Catch_work_payment",
                Token             = "processes/p1/tokens/t1",
                EventType         = "payment",
                CorrelationFilter = new() { [FlowConstants.EventSubscriptions.ProcessKey] = "processes/p1", [FlowConstants.EventSubscriptions.TokenKey] = "processes/p1/tokens/t1" },
                Target            = "processes/p1",
            },
        };
        var services = Provider(Repository(rows).Object, Mutation(rows).Object);
        var advisor = new FlowEventCatchHandler();

        var (definition, host, _) = BoundarySetup(new Message { Name = "payment" });
        var next = new UserTask { Name = "next" };
        definition.Elements.Add(next);
        var process = new SchemataProcess { CanonicalName = "processes/p1" };

        await advisor.ArmAsync(Context(services, process, definition, null, stateName: next.Name, previousStateName: host.Name));

        Assert.Empty(rows);
    }

    [Fact]
    public async SystemTask RemovesBoundarySubscription_WhenTokenTurnsTerminalWithoutLeavingTheHost() {
        var rows = new List<SchemataEventSubscription> {
            new() {
                SubscriptionId    = "flow:processes/p1:Catch_work_payment:processes/p1/tokens/t1",
                Kind              = FlowConstants.EventSubscriptions.Kind,
                Element           = "Catch_work_payment",
                Token             = "processes/p1/tokens/t1",
                EventType         = "payment",
                CorrelationFilter = new() { [FlowConstants.EventSubscriptions.ProcessKey] = "processes/p1", [FlowConstants.EventSubscriptions.TokenKey] = "processes/p1/tokens/t1" },
                Target            = "processes/p1",
            },
        };
        var services = Provider(Repository(rows).Object, Mutation(rows).Object);
        var advisor = new FlowEventCatchHandler();

        var (definition, host, _) = BoundarySetup(new Message { Name = "payment" });
        var process = new SchemataProcess { CanonicalName = "processes/p1" };

        await advisor.ArmAsync(Context(services, process, definition, null, stateName: host.Name, status: "Cancelled", previousStateName: host.Name));

        Assert.Empty(rows);
    }

    [Fact]
    public async SystemTask KeepsBoundarySignalSubscription_WhenSiblingStillOwnsTheHost() {
        var rows = new List<SchemataEventSubscription> {
            new() {
                SubscriptionId = "flow:processes/p1:Catch_work_payment:broadcast",
                Kind           = FlowConstants.EventSubscriptions.Kind,
                Element        = "Catch_work_payment",
                Token          = null,
                EventType      = "shutdown",
                Target         = "processes/p1",
            },
        };
        var services = Provider(Repository(rows).Object, Mutation(rows).Object);
        var advisor = new FlowEventCatchHandler();

        var (definition, host, _) = BoundarySetup(new Signal { Name = "shutdown" });
        var process = new SchemataProcess { CanonicalName = "processes/p1" };
        var sibling = new SchemataProcessToken {
            Process       = "processes/p1",
            CanonicalName = "processes/p1/tokens/t2",
            StateName     = host.Name,
            State         = "Active",
        };

        await advisor.ArmAsync(Context(services, process, definition, null, stateName: host.Name, status: "Cancelled", previousStateName: host.Name, otherTokens: [sibling]));

        Assert.Single(rows);
    }

    [Fact]
    public async SystemTask DoesNotAddBoundarySubscription_WhenTokenNotActive() {
        var rows = new List<SchemataEventSubscription>();
        var services = Provider(Repository(rows).Object, Mutation(rows).Object);
        var advisor = new FlowEventCatchHandler();

        var (definition, host, _) = BoundarySetup(new Message { Name = "payment" });
        var process = new SchemataProcess { CanonicalName = "processes/p1", State = "Completed" };

        await advisor.ArmAsync(Context(services, process, definition, null, stateName: host.Name, status: "Completed"));

        Assert.Empty(rows);
    }

    [Fact]
    public async SystemTask DoesNotAddBoundarySubscription_ForNonBusEventDefinitions() {
        var rows = new List<SchemataEventSubscription>();
        var services = Provider(Repository(rows).Object, Mutation(rows).Object);
        var advisor = new FlowEventCatchHandler();

        var (definition, host, _) = BoundarySetup(new ErrorDefinition { Name = "Boom" });
        var process = new SchemataProcess { CanonicalName = "processes/p1" };

        await advisor.ArmAsync(Context(services, process, definition, null, stateName: host.Name));

        Assert.Empty(rows);
    }

    [Fact]
    public async SystemTask RemovesBroadcastSignalSubscription_WhenWaitingCatchLeaves() {
        var rows = new List<SchemataEventSubscription> {
            new() {
                SubscriptionId = "flow:processes/p1:catch-sig:broadcast",
                Kind           = FlowConstants.EventSubscriptions.Kind,
                Element        = "catch-sig",
                Token          = null,
                EventType      = "shutdown",
                Target         = "processes/p1",
            },
        };
        var services = Provider(Repository(rows).Object, Mutation(rows).Object);
        var advisor = new FlowEventCatchHandler();

        var definition = new ProcessDefinition();
        definition.Elements.Add(new FlowEvent {
            Name       = "catch-sig",
            Position   = EventPosition.IntermediateCatch,
            Definition = new Signal { Name = "shutdown" },
        });
        var process = new SchemataProcess { CanonicalName = "processes/p1" };

        await advisor.ArmAsync(Context(services, process, definition, "next", previousWaitingAtName: "catch-sig"));

        Assert.Empty(rows);
    }

    [Fact]
    public async SystemTask KeepsBroadcastSignalSubscription_WhenAnotherTokenStillWaits() {
        var rows = new List<SchemataEventSubscription> {
            new() {
                SubscriptionId = "flow:processes/p1:catch-sig:broadcast",
                Kind           = FlowConstants.EventSubscriptions.Kind,
                Element        = "catch-sig",
                Token          = null,
                EventType      = "shutdown",
                Target         = "processes/p1",
            },
        };
        var services = Provider(Repository(rows).Object, Mutation(rows).Object);
        var advisor = new FlowEventCatchHandler();

        var definition = new ProcessDefinition();
        definition.Elements.Add(new FlowEvent {
            Name       = "catch-sig",
            Position   = EventPosition.IntermediateCatch,
            Definition = new Signal { Name = "shutdown" },
        });
        var process = new SchemataProcess { CanonicalName = "processes/p1" };
        var sibling = new SchemataProcessToken {
            Process       = "processes/p1",
            CanonicalName = "processes/p1/tokens/t2",
            StateName     = "catch-sig",
            WaitingAtName = "catch-sig",
            State         = "Waiting",
        };

        await advisor.ArmAsync(Context(services, process, definition, "next", previousWaitingAtName: "catch-sig", otherTokens: [sibling]));

        Assert.Single(rows);
    }

    [Fact]
    public async SystemTask RemovesBoundarySignalSubscription_WhenLastOwnerLeavesHost() {
        var rows = new List<SchemataEventSubscription> {
            new() {
                SubscriptionId = "flow:processes/p1:Catch_work_payment:broadcast",
                Kind           = FlowConstants.EventSubscriptions.Kind,
                Element        = "Catch_work_payment",
                Token          = null,
                EventType      = "shutdown",
                Target         = "processes/p1",
            },
        };
        var services = Provider(Repository(rows).Object, Mutation(rows).Object);
        var advisor = new FlowEventCatchHandler();

        var (definition, host, _) = BoundarySetup(new Signal { Name = "shutdown" });
        var next = new UserTask { Name = "next" };
        definition.Elements.Add(next);
        var process = new SchemataProcess { CanonicalName = "processes/p1" };

        await advisor.ArmAsync(Context(services, process, definition, null, stateName: next.Name, previousStateName: host.Name));

        Assert.Empty(rows);
    }

    [Fact]
    public async SystemTask KeepsBroadcastSignalSubscription_WhenSiblingWaitsAtSameGateway() {
        var rows = new List<SchemataEventSubscription> {
            new() {
                SubscriptionId = "flow:processes/p1:catch-sig:broadcast",
                Kind           = FlowConstants.EventSubscriptions.Kind,
                Element        = "catch-sig",
                Token          = null,
                EventType      = "shutdown",
                Target         = "processes/p1",
            },
        };
        var services = Provider(Repository(rows).Object, Mutation(rows).Object);
        var advisor = new FlowEventCatchHandler();

        var definition = GatewaySignalDefinition();
        var process = new SchemataProcess { CanonicalName = "processes/p1" };
        var sibling = new SchemataProcessToken {
            Process       = "processes/p1",
            CanonicalName = "processes/p1/tokens/t2",
            StateName     = "gw",
            WaitingAtName = "gw",
            State         = "Waiting",
        };

        await advisor.ArmAsync(Context(services, process, definition, "next", previousWaitingAtName: "gw", otherTokens: [sibling]));

        Assert.Single(rows);
    }

    [Fact]
    public async SystemTask RemovesBroadcastSignalSubscription_WhenLastGatewayWaiterLeaves() {
        var rows = new List<SchemataEventSubscription> {
            new() {
                SubscriptionId = "flow:processes/p1:catch-sig:broadcast",
                Kind           = FlowConstants.EventSubscriptions.Kind,
                Element        = "catch-sig",
                Token          = null,
                EventType      = "shutdown",
                Target         = "processes/p1",
            },
        };
        var services = Provider(Repository(rows).Object, Mutation(rows).Object);
        var advisor = new FlowEventCatchHandler();

        var definition = GatewaySignalDefinition();
        var process = new SchemataProcess { CanonicalName = "processes/p1" };

        await advisor.ArmAsync(Context(services, process, definition, "next", previousWaitingAtName: "gw"));

        Assert.Empty(rows);
    }

    private static ProcessDefinition GatewaySignalDefinition() {
        var gateway = new EventBasedGateway { Name = "gw" };
        var catchEvent = new FlowEvent {
            Name       = "catch-sig",
            Position   = EventPosition.IntermediateCatch,
            Definition = new Signal { Name = "shutdown" },
        };
        var definition = new ProcessDefinition();
        definition.Elements.Add(gateway);
        definition.Elements.Add(catchEvent);
        definition.Flows.Add(new() { Source = gateway, Target = catchEvent });
        return definition;
    }

    private static IServiceProvider Provider(
        IRepository<SchemataEventSubscription>       repository,
        IResourceMutation<SchemataEventSubscription> mutation
    ) {
        var services = new Mock<IServiceProvider>(MockBehavior.Strict);
        services.Setup(s => s.GetService(typeof(IEventSubscriptionSource))).Returns(Mock.Of<IEventSubscriptionSource>());
        services.Setup(s => s.GetService(typeof(IRepository<SchemataEventSubscription>))).Returns(repository);
        services.Setup(s => s.GetService(typeof(IResourceMutation<SchemataEventSubscription>))).Returns(mutation);
        return services.Object;
    }

    private static FlowTransitionContext Context(
        IServiceProvider                     services,
        SchemataProcess                      process,
        ProcessDefinition                    definition,
        string?                              waitingAtName,
        string?                              previousWaitingAtName = null,
        string?                              stateName             = null,
        string?                              status                = null,
        string?                              previousStateName     = null,
        IReadOnlyList<SchemataProcessToken>? otherTokens           = null
    ) {
        var token = new TokenSnapshot {
            CanonicalName = "processes/p1/tokens/t1",
            ScopeName     = string.Empty,
            StateName     = stateName ?? waitingAtName ?? "post-wait",
            WaitingAtName = waitingAtName,
            Status        = status ?? (waitingAtName is null ? "Active" : "Waiting"),
        };

        SchemataProcessTransition[] transitions = [];
        if (previousStateName is not null) {
            transitions = [new() { Token = token.CanonicalName, Previous = previousStateName }];
        }

        var unit = Mock.Of<IUnitOfWork>();
        var execution = new FlowExecutionContext(unit, services) {
            CreateProcessAsync   = (_, _) => throw new InvalidOperationException("Unexpected process creation."),
            CreateTokenAsync     = (_, _) => throw new InvalidOperationException("Unexpected token creation."),
            PersistSnapshotAsync = (_, _) => throw new InvalidOperationException("Unexpected snapshot persistence."),
        };
        return new() {
            Definition            = definition,
            Snapshot              = new() { Process = process, Tokens = [..otherTokens ?? []], Transitions = transitions },
            Token                 = token,
            PreviousWaitingAtName = previousWaitingAtName,
            UnitOfWork            = unit,
            Execution             = execution,
        };
    }

    private static (ProcessDefinition Definition, SchemataProcess Process) MessageCatchSetup() {
        var definition = new ProcessDefinition();
        definition.Elements.Add(new FlowEvent {
            Name       = "catch-msg",
            Position   = EventPosition.IntermediateCatch,
            Definition = new Message { Name = "payment" },
        });
        return (definition, new() { CanonicalName = "processes/p1" });
    }

    private static (ProcessDefinition Definition, UserTask Host, FlowEvent Boundary) BoundarySetup(
        IEventDefinition eventDefinition
    ) {
        var host = new UserTask { Name = "work" };
        var boundary = new FlowEvent {
            Name       = "Catch_work_payment",
            Position   = EventPosition.Boundary,
            Definition = eventDefinition,
            AttachedTo = host,
        };

        var definition = new ProcessDefinition();
        definition.Elements.Add(host);
        definition.Elements.Add(boundary);
        return (definition, host, boundary);
    }

    private static Mock<IRepository<SchemataEventSubscription>> Repository(List<SchemataEventSubscription> rows) {
        var records = new Mock<IRepository<SchemataEventSubscription>>();
        records.Setup(r => r.FirstOrDefaultAsync(
                          It.IsAny<Func<IQueryable<SchemataEventSubscription>,
                              IQueryable<SchemataEventSubscription>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
               .Returns((
                            Func<IQueryable<SchemataEventSubscription>, IQueryable<SchemataEventSubscription>>
                                predicate,
                            CancellationToken _,
                            QueryOptions _
                        ) => new(predicate(rows.AsQueryable()).FirstOrDefault()));
        return records;
    }

    private static Mock<IResourceMutation<SchemataEventSubscription>> Mutation(List<SchemataEventSubscription> rows) {
        var mutation = new Mock<IResourceMutation<SchemataEventSubscription>>();
        mutation.Setup(m => m.CreateAsync(
                           It.IsAny<SchemataEventSubscription>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()))
                .Callback((SchemataEventSubscription row, IUnitOfWork? _, CancellationToken _) => rows.Add(row))
                .ReturnsAsync(MutationResult.Applied);
        mutation.Setup(m => m.UpdateAsync(
                           It.IsAny<SchemataEventSubscription>(), It.IsAny<IUnitOfWork?>(), It.IsAny<Operations>(),
                           It.IsAny<CancellationToken>()))
                .ReturnsAsync(MutationResult.Applied);
        mutation.Setup(m => m.DeleteAsync(
                           It.IsAny<SchemataEventSubscription>(), It.IsAny<IUnitOfWork?>(), It.IsAny<Operations>(),
                           It.IsAny<CancellationToken>()))
                .Callback((SchemataEventSubscription row, IUnitOfWork? _, Operations _, CancellationToken _) => rows.Remove(row))
                .ReturnsAsync(MutationResult.Applied);
        return mutation;
    }
}
