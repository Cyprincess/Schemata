using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Flow.Skeleton;
using Xunit;

namespace Schemata.Flow.Foundation.Integration.Tests;

public sealed class ProcessDefinitionQueryShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Project_The_Registered_Graph_Through_The_Default_Query_Pipeline(bool keyed) {
        var registry = new Mock<IProcessRegistry>();
        registry.Setup(value => value.GetRegisteredProcesses()).Returns([CreateRegistration()]);
        var advisor = new RecordingQueryAdvisor();
        await using var services = new ServiceCollection()
                                  .AddSingleton(registry.Object)
                                  .AddSingleton<IRequestPipelineAdvisor<ListProcessDefinitionsQuery, IReadOnlyList<ProcessDefinitionInfo>>>(advisor)
                                  .AddSchemataFlow()
                                  .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var request = new ListProcessDefinitionsQuery("orders", "1");

        var results = keyed
            ? await scope.ServiceProvider.GetRequiredService<IRequestExecutor>().ExecuteAsync<ListProcessDefinitionsQuery, IReadOnlyList<ProcessDefinitionInfo>>(
                request, new AdviceContext(scope.ServiceProvider), FlowConstants.Handlers.Default, null, CancellationToken.None)
            : await scope.ServiceProvider.GetRequiredService<IRequestDispatcher>().SendAsync<ListProcessDefinitionsQuery, IReadOnlyList<ProcessDefinitionInfo>>(
                request, CancellationToken.None);

        var info = Assert.Single(results);
        Assert.Equal(("definitions/orders/versions/1", "1", "Orders", "Order fulfilment flow"),
            (info.CanonicalName, info.Version, info.DisplayName, info.Description));
        Assert.Equal(8, info.Elements.Count);
        Assert.Equal("eventSub", Assert.Single(info.Elements, element => element.Name == "archive").Scope);
        Assert.Equal(4, info.Flows.Count);
        Assert.Equal("approve", Assert.Single(info.Messages).Name);
        Assert.Equal(1, advisor.Count);
    }

    private static ProcessRegistration CreateRegistration() {
        var message = new Message {
            Name         = "approve",
            DisplayName  = "Approve",
            Description  = "Approval message",
            DisplayNames = new() { ["zh-Hans"] = "批准消息" },
            Descriptions = new() { ["zh-Hans"] = "批准消息说明" },
        };
        var start = new StartEvent {
            Name         = "begin",
            DisplayName  = "Begin",
            Description  = "Start processing",
            DisplayNames = new() { ["zh-Hans"] = "开始" },
            Descriptions = new() { ["zh-Hans"] = "开始处理" },
        };
        var task = new NoneTask {
            Name                = "review",
            DisplayName         = "Review",
            Description         = "Review the order",
            LoopCharacteristics = new StandardLoopCharacteristics(),
        };
        var gateway = new EventBasedGateway { Name = "Await_review", DisplayName = "Await review" };
        var catchEvent = new FlowEvent {
            Name         = "Catch_Await_review_approve",
            DisplayName  = "Await approval",
            DisplayNames = new() { ["zh-Hans"] = "等待批准" },
            Position     = EventPosition.IntermediateCatch,
            Definition   = message,
        };
        var boundary = new FlowEvent {
            Name         = "On_review_approve",
            DisplayName  = "Review approved",
            Position     = EventPosition.Boundary,
            Definition   = message,
            AttachedTo   = task,
            Interrupting = false,
        };
        var subTask = new NoneTask { Name = "archive", DisplayName = "Archive" };
        var sub = new EmbeddedSubProcess {
            Name             = "eventSub",
            DisplayName      = "Event subprocess",
            TriggeredByEvent = true,
        };
        sub.Children.Add(subTask);
        var end = new EndEvent { Name = "done", DisplayName = "Done", IsTerminate = true };

        var definition = new ProcessDefinition {
            Name         = "orders",
            DisplayName  = "Orders",
            Description  = "Order fulfilment flow",
            DisplayNames = new() { ["zh-Hans"] = "订单流程" },
            Descriptions = new() { ["zh-Hans"] = "订单履约流程" },
        };
        definition.Elements.AddRange([start, task, gateway, catchEvent, boundary, sub, end]);
        definition.Flows.AddRange([
            new() {
                Source       = start,
                Target       = task,
                Condition    = Mock.Of<IConditionExpression>(),
                DisplayName  = "Begin review",
                Description  = "Move into review",
                DisplayNames = new() { ["zh-Hans"] = "开始复核" },
                Descriptions = new() { ["zh-Hans"] = "进入复核阶段" },
            },
            new() { Source = task, Target = gateway, IsDefault = true },
            new() { Source = gateway, Target = catchEvent },
            new() { Source = catchEvent, Target = end },
        ]);
        definition.Messages.Add(message);

        return new() {
            Name          = "orders",
            Engine        = "StateMachine",
            Definition    = definition,
        };
    }

    private sealed class RecordingQueryAdvisor : IRequestPipelineAdvisor<ListProcessDefinitionsQuery, IReadOnlyList<ProcessDefinitionInfo>>
    {
        public int Count { get; private set; }

        public int Order => 0;

        public Task<IReadOnlyList<ProcessDefinitionInfo>> AdviseAsync(
            AdviceContext                                                    ctx,
            ListProcessDefinitionsQuery                                      a1,
            RequestHandlerContinuation<IReadOnlyList<ProcessDefinitionInfo>> next,
            CancellationToken                                                ct = default) {
            Count++;
            return next(ct);
        }
    }
}
