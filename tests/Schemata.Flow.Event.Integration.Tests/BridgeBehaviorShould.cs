using Schemata.Tests.FlowTransport;
using FlowRunner = Schemata.Flow.Foundation.FlowRunner<Schemata.Flow.Skeleton.Entities.SchemataProcess, Schemata.Flow.Skeleton.Entities.SchemataProcessToken>;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Core;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Event.Skeleton;
using Schemata.Flow.Event.Handlers;
using Schemata.Flow.Foundation;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Foundation.Integration.Tests.Fixtures;
using Schemata.Flow.Event.Integration.Tests.Fixtures;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;

namespace Schemata.Flow.Event.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class BridgeBehaviorShould : IClassFixture<EfCoreFlowFixture>
{
    private readonly EfCoreFlowFixture _fixture;

    public BridgeBehaviorShould(EfCoreFlowFixture fixture) { _fixture = fixture; }

    [Fact]
    public async Task Forward_Typed_Bus_Payload_To_The_Addressed_Message_Token() {
        _fixture.CatchKinds.Add(FlowCatchKind.Message);

        using (var scope = _fixture.CreateScope()) {
            var registry = scope.ServiceProvider.GetRequiredService<IProcessRegistry>();
            await registry.RegisterAsync<ApprovalProcess>();
        }

        var order   = await CreateOrderAsync();
        var process = await StartAsync(order);
        await CompleteAsync(process);
        var token   = await ReadTokenAsync(process.CanonicalName!);
        Assert.Equal("Await_Review", token.WaitingAtName);

        using (var scope = _fixture.CreateScope()) {
            await scope.ServiceProvider.GetRequiredService<IProcessRegistry>()
                .RegisterAsync<OriginalFlow>(configure: c => {
                    c.Name = nameof(ApprovalProcess); c.Version = "replacement"; c.IsLatest = true;
                });
        }

        using (var scope = _fixture.CreateScope()) {
            await new FlowEventHandler().HandleAsync(new ApprovalPayload { Approved = true },
                [
                    new(
                        $"flow:{process.CanonicalName!}:Catch_Await_Review_Payment:{token.CanonicalName}",
                        FlowConstants.EventSubscriptions.Kind,
                        nameof(ApprovalProcess.Payment),
                        process.CanonicalName!,
                        token.CanonicalName,
                        "Catch_Await_Review_Payment"),
                ],
                new AdviceContext(scope.ServiceProvider), CancellationToken.None);
        }

        var advanced = await ReadTokenAsync(process.CanonicalName!);
        Assert.Equal("Approved", advanced.StateName);
        Assert.Null(advanced.WaitingAtName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_Publish_Completes_Matched_Flow_Without_Another_Broker_Frame(bool rabbitMqBeforeFlow) {
        const string name = "local.flow.notice.v1";
        using var broker = new BrokerPair($"flow-event-{Guid.NewGuid():n}", autoForward: true);
        var matches = new ConcurrentQueue<DeliverMatchedCatchRequest>();
        var worker = new EfCoreFlowFixture {
            ConfigureBeforeFlow = rabbitMqBeforeFlow ? services => broker.ConfigureWorker(services) : null,
            ConfigureServices = services => {
                var schema = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
                schema.UseEvent().RegisterEvent<LocalFlowNotice>(name)
                      .UseProducer(producer => producer.UseInProcess())
                      .UseConsumer(consumer => consumer.UseInProcess().MatchDynamic(FlowConstants.EventSubscriptions.Kind));
                schema.UseFlow().UseEvent();
                schema.Invoke(services);
                services.AddSingleton<IRequestPipelineAdvisor<DeliverMatchedCatchRequest, SignalDeliveryResult>>(new RecordMatchedCatch(matches));
                if (!rabbitMqBeforeFlow) broker.ConfigureWorker(services);
            },
        };
        try {
            await worker.InitializeAsync();
            using var workerScope = worker.CreateScope();
            await workerScope.ServiceProvider.GetRequiredService<IProcessRegistry>()
                .RegisterAsync<WorkerNoticeProcess>(FlowConstants.Engines.Bpmn);

            var services = new ServiceCollection().AddLogging();
            services.AddSchemataJsonSerializer();
            services.AddSchemataFlow();
            broker.ConfigureClient(services);
            await using var client = services.BuildServiceProvider();
            await broker.RunWorkerAsync(workerScope.ServiceProvider, BrokerPair.Timeout, CancellationToken.None, async ct => {
                using var caller = client.CreateScope();
                var process = await caller.ServiceProvider.GetRequiredService<FlowRunner>()
                    .StartAsync(nameof(WorkerNoticeProcess), ct: ct);
                var request = Assert.Single(broker.Requests);
                Assert.Equal(request.DeliveryTag, await broker.WaitForAckAsync(request.DeliveryTag, BrokerPair.Timeout, ct));
                Assert.Single(broker.Replies);

                using (var publish = worker.CreateScope()) {
                    await publish.ServiceProvider.GetRequiredService<IEventBus>().PublishAsync(new LocalFlowNotice("go"), ct);
                }

                var match = Assert.Single(matches);
                Assert.Equal(process.CanonicalName, match.ProcessCanonicalName);
                Assert.Equal(name, match.EventName);
                Assert.Equal("event-catch", Assert.Single(match.Elements));
                Assert.Null(match.Token);

                using var verify = worker.CreateScope();
                var processes = verify.ServiceProvider.GetRequiredService<IRepository<SchemataProcess>>();
                Assert.Equal("Completed", (await processes.FindAsync([process.Uid], ct))?.State);
                Assert.Single(broker.Requests);
                Assert.Single(broker.Replies);
            });
        } finally {
            await worker.DisposeAsync();
        }
    }

    private sealed class RecordMatchedCatch(ConcurrentQueue<DeliverMatchedCatchRequest> matches)
        : IRequestPipelineAdvisor<DeliverMatchedCatchRequest, SignalDeliveryResult>
    {
        public int Order => 0;

        public Task<SignalDeliveryResult> AdviseAsync(AdviceContext context, DeliverMatchedCatchRequest request,
            RequestHandlerContinuation<SignalDeliveryResult> next, CancellationToken ct) {
            matches.Enqueue(request);
            return next(ct);
        }
    }

    public sealed record LocalFlowNotice(string Code) : IEvent;

    public sealed class WorkerNoticeProcess : ProcessDefinition
    {
        public WorkerNoticeProcess() {
            var start = new FlowEvent { Name = "start", Position = EventPosition.Start };
            var signal = new Signal { Name = "local.flow.notice.v1" };
            var caught = new FlowEvent { Name = "event-catch", Position = EventPosition.IntermediateCatch, Definition = signal };
            var end = new FlowEvent { Name = "end", Position = EventPosition.End };
            Elements.AddRange([start, caught, end]);
            Signals.Add(signal);
            Flows.AddRange([new() { Source = start, Target = caught }, new() { Source = caught, Target = end }]);
        }
    }

    private async Task<Order> CreateOrderAsync() {
        using var scope      = _fixture.CreateScope();
        var       repository = scope.ServiceProvider.GetRequiredService<IRepository<Order>>();
        var order = new Order {
            Uid           = Guid.NewGuid(),
            Name          = Guid.NewGuid().ToString("n"),
            CanonicalName = $"orders/{Guid.NewGuid():n}",
            Timestamp     = Guid.NewGuid(),
            State         = "new",
        };

        await repository.AddAsync(order);
        await repository.CommitAsync();
        return order;
    }

    private async Task<SchemataProcess> StartAsync(Order order) {
        using var scope      = _fixture.CreateScope();
        var       repository = scope.ServiceProvider.GetRequiredService<IRepository<Order>>();
        var       current    = await repository.FindAsync([order.Uid]);
        Assert.NotNull(current);
        var runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
        return await runner.StartAsync(nameof(ApprovalProcess), current, null, null, CancellationToken.None);
    }

    private async Task CompleteAsync(SchemataProcess process) {
        using var scope  = _fixture.CreateScope();
        var       runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
        await runner.CompleteAsync(process, null, null, CancellationToken.None);
    }

    private async Task<SchemataProcessToken> ReadTokenAsync(string process) {
        using var scope      = _fixture.CreateScope();
        var       repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcessToken>>();
        var token = await repository.FirstOrDefaultAsync(query => query.Where(current => current.Process == process));
        Assert.NotNull(token);
        return token;
    }

}