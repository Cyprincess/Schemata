using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Messaging.Skeleton.Advisors;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Scheduling.Commands;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;
using Xunit;

namespace Schemata.Push.Tests;

public class PushEntryEquivalenceShould
{
    [Fact]
    public async Task Send_Facade_Forwards_Context_Through_Dispatcher_And_Isolates_Transport_Failure() {
        var captured      = new TaskCompletionSource<PushContext>();
        var pushAdvisor   = new CapturingPushAdvisor(captured);
        var commandAdvisor = new MarkerCommandAdvisor();
        var services      = new ServiceCollection();
        services.AddSingleton<IRequestPipelineAdvisor<SendPushRequest, ImmutableArray<TransportResult>>>(commandAdvisor);
        services.AddSingleton<IRequestPipelineAdvisor<SendPushRequest, ImmutableArray<TransportResult>>>(pushAdvisor);
        services.AddSingleton<IPushTransport>(new ImmediateTransport("sent"));
        services.AddSingleton<IPushTransport>(new ThrowingTransport("failed"));
        services.AddSchemataPush();
        using var provider = services.BuildServiceProvider();

        var results = await CollectAsync(provider.GetRequiredService<IPushService>()
                                              .SendAsync(new("message", new RecipientTarget("users/one"))));

        var context = await captured.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("message", context.Message);
        Assert.Equal("users/one", Assert.IsType<RecipientTarget>(context.Target).Subject);
        Assert.Same(commandAdvisor.Context, pushAdvisor.Context);

        Assert.Contains(results, result => result.Transport == "sent" && result.Status == TransportStatus.Sent);
        Assert.Contains(results, result => result.Transport == "failed"
                                        && result.Status == TransportStatus.Failed
                                        && result.Error == "transport failed");
    }


    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Caller_Cancellation_Propagates_And_Preserves_Completed_Transport_Results() {
        using var cancellation = new CancellationTokenSource();
        var sent = TransportResult.Sent("accepted", provider: "message/one");
        var accepted = new Mock<IPushTransport>();
        accepted.Setup(value => value.TrySendAsync(It.IsAny<PushContext>(), cancellation.Token))
                .Returns(new ValueTask<TransportResult>(sent));
        var blocked = new Mock<IPushTransport>();
        blocked.Setup(value => value.TrySendAsync(It.IsAny<PushContext>(), cancellation.Token))
               .Returns(() => {
                   cancellation.Cancel();
                   return ValueTask.FromCanceled<TransportResult>(cancellation.Token);
               });
        var services = new ServiceCollection();
        services.AddSingleton(accepted.Object);
        services.AddSingleton(blocked.Object);
        services.AddSchemataPush();
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();

        var error = await Assert.ThrowsAsync<PushDeliveryCanceledException>(() =>
            CollectAsync(push.SendAsync(new("notice", new BroadcastTarget()), cancellation.Token)));

        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Same(sent, Assert.Single(error.Results));
    }

    [Fact]
    public async Task GetForOwner_Facade_Materializes_Repository_Before_First_Yield() {
        var stream = new TrackingAsyncEnumerable([
            Subscription("one"),
            Subscription("two"),
            Subscription("three"),
        ]);
        var repository = new Mock<IRepository<SchemataPushSubscription>>();
        repository.Setup(value => value.ListAsync<SchemataPushSubscription>(
                             It.IsAny<Func<IQueryable<SchemataPushSubscription>, IQueryable<SchemataPushSubscription>>>(),
                             It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns(stream);
        var services = new ServiceCollection();
        services.AddSingleton(repository.Object);
        services.AddSchemataPush();
        using var provider = services.BuildServiceProvider();
        await using var enumerator = provider.GetRequiredService<IPushSubscriptionManager>()
                                             .GetForOwnerAsync("owners/one")
                                             .GetAsyncEnumerator();

        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(4, stream.MoveNextCalls);
    }


    [Theory]
    [InlineData("text")]
    [InlineData("bytes")]
    [InlineData("json")]
    [Trait("Layer", "Integration")]
    public void Send_And_Schedule_Contracts_Preserve_Payload_Bytes(string kind) {
        using var json = JsonDocument.Parse("""{ "message" : "hello\u0021" }""");
        (object payload, byte[] expected) = kind switch {
            "text" => ((object)"\"hello\"", "\"hello\""u8.ToArray()),
            "bytes" => (new byte[] { 0, 255, 1 }, new byte[] { 0, 255, 1 }),
            _ => (json.RootElement, """{ "message" : "hello\u0021" }"""u8.ToArray()),
        };
        var send = RoundTrip(new SendPushRequest(new(payload, new BroadcastTarget())));
        Assert.Equal(expected, send.Context.GetPayloadBytes());
        Assert.IsType<BroadcastTarget>(send.Context.Target);

        var at = new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var schedule = RoundTrip(new SchedulePushRequest(
            new(payload, new TopicTarget("alerts")), at));
        Assert.Equal(expected, schedule.Context.GetPayloadBytes());
        Assert.Equal("alerts", Assert.IsType<TopicTarget>(schedule.Context.Target).Topic);
        Assert.Equal(at, schedule.At);
    }

    [Fact]
    public void Subscription_Contracts_Round_Trip_Through_Json() {
        var add = RoundTrip(new AddPushSubscriptionRequest(
            "owners/one", "email", "primary", new() { ["locale"] = "en" }));
        Assert.Equal("owners/one", add.Owner);
        Assert.Equal("email", add.Provider);
        Assert.Equal("primary", add.ProviderKey);
        Assert.NotNull(add.Metadata);
        Assert.Equal("en", add.Metadata!["locale"]);

        var remove = RoundTrip(new RemovePushSubscriptionRequest("owners/one", "email", "primary"));
        Assert.Equal(("owners/one", "email", "primary"), (remove.Owner, remove.Provider, remove.ProviderKey));

        var get = RoundTrip(new GetPushSubscriptionsQuery("owners/one", "email"));
        Assert.Equal(("owners/one", "email"), (get.Owner, get.Provider));

        var exists = RoundTrip(new ExistsPushSubscriptionQuery("owners/one", "email", "primary"));
        Assert.Equal(("owners/one", "email", "primary"), (exists.Owner, exists.Provider, exists.ProviderKey));
    }

    private static T RoundTrip<T>(T request) where T : class {
        var json = JsonSerializer.Serialize(request, SchemataJson.Default);
        Assert.False(string.IsNullOrWhiteSpace(json));
        return Assert.IsType<T>(JsonSerializer.Deserialize<T>(json, SchemataJson.Default));
    }


    private static async Task<List<T>> CollectAsync<T>(IAsyncEnumerable<T> source) {
        var results = new List<T>();
        await foreach (var item in source) {
            results.Add(item);
        }

        return results;
    }

    private static SchemataPushSubscription Subscription(string key) {
        return new() { Owner = "owners/one", Provider = "email", ProviderKey = key };
    }

    private sealed class MarkerCommandAdvisor : IRequestPipelineAdvisor<SendPushRequest, ImmutableArray<TransportResult>>
    {
        public AdviceContext? Context { get; private set; }

        public int Order => 0;

        public Task<ImmutableArray<TransportResult>> AdviseAsync(
            AdviceContext                                            ctx,
            SendPushRequest                                          request,
            RequestHandlerContinuation<ImmutableArray<TransportResult>> next,
            CancellationToken                                        ct = default) {
            Context = ctx;
            return next(ct);
        }
    }

    private sealed class CapturingPushAdvisor(TaskCompletionSource<PushContext> capture)
        : IRequestPipelineAdvisor<SendPushRequest, ImmutableArray<TransportResult>>
    {
        public AdviceContext? Context { get; private set; }

        public int Order => 0;

        public Task<ImmutableArray<TransportResult>> AdviseAsync(
            AdviceContext                                               ctx,
            SendPushRequest                                             request,
            RequestHandlerContinuation<ImmutableArray<TransportResult>> next,
            CancellationToken                                           ct = default
        ) {
            Context = ctx;
            capture.TrySetResult(request.Context);
            return next(ct);
        }
    }

    private sealed class ImmediateTransport(string name) : IPushTransport
    {
        public string Name => name;

        public ValueTask<TransportResult> TrySendAsync(PushContext context, CancellationToken ct) {
            return ValueTask.FromResult(TransportResult.Sent(name));
        }
    }

    private sealed class ThrowingTransport(string name) : IPushTransport
    {
        public string Name => name;

        public ValueTask<TransportResult> TrySendAsync(PushContext context, CancellationToken ct) {
            throw new InvalidOperationException("transport failed");
        }
    }

    private sealed class TrackingAsyncEnumerable(IReadOnlyList<SchemataPushSubscription> rows)
        : IAsyncEnumerable<SchemataPushSubscription>, IAsyncEnumerator<SchemataPushSubscription>
    {
        private int _index = -1;

        public int MoveNextCalls { get; private set; }

        public SchemataPushSubscription Current => rows[_index];

        public IAsyncEnumerator<SchemataPushSubscription> GetAsyncEnumerator(CancellationToken ct = default) {
            return this;
        }

        public ValueTask<bool> MoveNextAsync() {
            MoveNextCalls++;
            return ValueTask.FromResult(++_index < rows.Count);
        }

        public ValueTask DisposeAsync() { return ValueTask.CompletedTask; }
    }
}
