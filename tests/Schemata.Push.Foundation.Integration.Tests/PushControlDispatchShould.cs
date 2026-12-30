using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Commands;
using Schemata.Scheduling.Skeleton;
using Schemata.Push.Skeleton.Models;
using Xunit;
using static Schemata.Push.Foundation.Integration.Tests.Fixtures.PushSchedulingFixture;

namespace Schemata.Push.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class PushControlDispatchShould
{
    private static readonly DateTimeOffset Now = new(2026, 9, 1, 10, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("fixed")]
    [InlineData("recipient")]
    public async Task Local_Control_Preserves_Content_Target_Options_And_Independent_Subject(string kind) {
        PushAttempt? delivered = null;
        var transport = new Mock<IPushTransport>();
        transport.Setup(v => v.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
                 .Returns((PushAttempt attempt, CancellationToken _) => {
                     delivered = attempt;
                     return ValueTask.FromResult(new TransportResult(TransportStatus.Accepted, Receipt: "r-1"));
                 });
        var policy = new Mock<IPushControlPolicy>(MockBehavior.Strict);
        policy.Setup(p => p.AuthorizeAsync(It.IsAny<ClaimsPrincipal?>(),
            It.Is<SendPushRequest>(r => r.Mode == PushMode.Immediate && r.At == null &&
                r.SubmittedAt == Now && r.Notification.Id == "payment-17" &&
                r.Notification.OccurredAt == Now.AddMinutes(-3)), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.CompletedTask);
        await using var host = await SqliteScheduleHarness.CreateAsync(Now, services => {
            services.AddKeyedSingleton("receiver", transport.Object);
            services.AddKeyedSingleton<IPushControlPolicy>("receiver", policy.Object);
            services.AddKeyedScoped<IPushTransport>("unselected", (_, _) => throw new InvalidOperationException("Unselected transport."));
        });
        var ep = await EnrollAsync(host.Services, "users/merchant", "receiver", "a");
        await EnrollAsync(host.Services, "users/other", "receiver", "b");
        using var scope = host.Services.CreateScope();

        var wire = new SendPushWireRequest {
            Id        = "payment-17",
            Mode      = "immediate",
            Content   = new(PushConstants.Content.Json, PushConstants.MediaTypes.Json, """{"ok":true}"""u8.ToArray()),
            Target    = kind == "fixed"
                ? new("fixed", Topic: "payment.authorized", Endpoints: [new(ep.Reference, ep.Version)])
                : new("recipient", Topic: "payment.authorized", Subject: "users/merchant"),
            Options   = new(PushPriority.Low, TimeSpan.FromSeconds(60), "collapse", "dedup"),
            Subject   = "payments/payment-17",
            Source    = "/billing",
            OccurredAt = Now.AddMinutes(-3),
        };

        var result = await scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
                                .SendAsync<SendPushControlRequest, PushResult>(
                                    new(Principal(), wire, Now), CancellationToken.None);

        var executed = Assert.IsType<PushExecuted>(result);
        Assert.Equal(PushSummary.AllAccepted, executed.Report.Summary);
        Assert.NotNull(delivered);
        Assert.Equal(ep, delivered.Delivery.Endpoint);
        Assert.Equal("""{"ok":true}"""u8.ToArray(), delivered.Delivery.Content.Bytes.ToArray());
        Assert.Equal(PushPriority.Low, delivered.Delivery.Options.Priority);
        Assert.Equal(Now.AddSeconds(60), delivered.Delivery.ExpiresAt);
        Assert.Equal("collapse", delivered.Delivery.Options.CollapseKey);
        Assert.Equal("dedup", delivered.Delivery.Options.DedupId);
        Assert.Equal("payment.authorized", delivered.Delivery.Topic);
        Assert.Equal("/billing", delivered.Delivery.Source);
        Assert.Equal(Now.AddMinutes(-3), delivered.Delivery.OccurredAt);
        Assert.Equal("payments/payment-17", delivered.Delivery.Subject);
        transport.Verify(value => value.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Audience_Policy_Rejects_Normalized_Fixed_Submission_Before_Any_Delivery_Or_Trigger() {
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        var first = new Mock<IPushTransport>(MockBehavior.Strict);
        var second = new Mock<IPushTransport>(MockBehavior.Strict);
        var policy = new Mock<IPushAudiencePolicy>(MockBehavior.Strict);
        var at = Now.AddHours(1);
        var endpoint = new PushEndpoint("first", "pushSubscriptions/first", Guid.NewGuid());
        var binding = new SubscriptionRef(endpoint.Reference, endpoint.Version);
        var denial = new PermissionDeniedException();
        policy.Setup(p => p.AuthorizeAsync(It.Is<SendPushRequest>(r =>
            r.Mode == PushMode.Scheduled && r.At == at && r.SubmittedAt == Now
            && r.Notification.Target is FixedTarget && ((FixedTarget)r.Notification.Target).Endpoints.Length == 1
            && ((FixedTarget)r.Notification.Target).Endpoints[0] == binding), It.IsAny<CancellationToken>()))
              .Throws(denial);
        using var provider = Services([("first", first.Object), ("second", second.Object)], s => {
            UseBindings(s, endpoint);
            s.AddKeyedSingleton<IPushControlPolicy>("first", new AllowAllSendPolicy());
            s.AddKeyedSingleton<IPushControlPolicy>("second", new AllowAllSendPolicy());
            s.AddSingleton(policy.Object);
            s.AddSingleton(scheduler.Object);
        });
        using var scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var wire = new SendPushWireRequest {
            Id = "denied",
            Mode = "scheduled",
            At = at,
            Content = new(PushConstants.Content.Bytes, PushConstants.MediaTypes.OctetStream, [1]),
            Target = new("fixed", Endpoints: [binding, binding]),
        };

        Assert.Same(denial, await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            dispatcher.SendAsync<SendPushControlRequest, PushResult>(new(Principal(), wire, Now))));
        scheduler.VerifyNoOtherCalls();
        first.VerifyNoOtherCalls();
        second.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("unknown", null)]
    [InlineData("topic", "")]
    [InlineData("channel", " ")]
    [InlineData("recipient", null)]
    [InlineData("custom", "")]
    [InlineData("fixed", null)]
    public async Task Invalid_Or_Missing_Target_Produces_Zero_Deliveries(string? kind, string? field) {
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        using var provider = Services([("receiver", transport.Object)], s => s.AddKeyedSingleton<IPushControlPolicy>("receiver", new AllowAllSendPolicy()));
        using var scope    = provider.CreateScope();

        var wire = new SendPushWireRequest {
            Id        = "n-1",
            Mode      = "immediate",
            Content   = new(PushConstants.Content.Bytes, PushConstants.MediaTypes.OctetStream, [1]),
            Target    = kind switch {
                null        => null,
                "topic"     => new(kind, Topic: field),
                "channel"   => new(kind, Channel: field),
                "recipient" => new(kind, Subject: field),
                "custom"    => new(kind, CustomKind: field),
                _           => new(kind),
            },
        };

        await Assert.ThrowsAsync<InvalidArgumentException>(() => scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
            .SendAsync<SendPushControlRequest, PushResult>(new(Principal(), wire, Now)));

        transport.Verify(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Missing_Send_Policy_On_Installed_Provider_Denies_External_Recipient_Submission() {
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        using var provider = Services([("internal-only", transport.Object)]);
        using var scope    = provider.CreateScope();
        var dispatcher     = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        var internalWire = new SendPushWireRequest {
            Id        = "n-internal",
            Mode      = "immediate",
            Content   = new(PushConstants.Content.Bytes, PushConstants.MediaTypes.OctetStream, [1]),
            Target    = new("recipient", Subject: "users/one"),
        };
        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            dispatcher.SendAsync<SendPushControlRequest, PushResult>(new(Principal(), internalWire, Now)));

        transport.Verify(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Scheduled_Control_Delivers_Only_To_The_Provider_That_Granted_Permission() {
        var due = Now.AddHours(1);
        var clock = new MutableTimeProvider(Now);
        var sent = new List<PushAttempt>();
        var allowed = new Mock<IPushControlPolicy>(MockBehavior.Strict);
        var denied = new Mock<IPushControlPolicy>(MockBehavior.Strict);
        var authorization = new List<string>();
        allowed.Setup(value => value.AuthorizeAsync(It.IsAny<ClaimsPrincipal?>(),
                    It.Is<SendPushRequest>(request => request.Mode == PushMode.Scheduled && request.At == due && request.SubmittedAt == Now),
                    It.IsAny<CancellationToken>()))
               .Callback(() => authorization.Add("first")).Returns(ValueTask.CompletedTask);
        denied.Setup(value => value.AuthorizeAsync(It.IsAny<ClaimsPrincipal?>(),
                   It.Is<SendPushRequest>(request => request.Mode == PushMode.Scheduled && request.At == due && request.SubmittedAt == Now),
                   It.IsAny<CancellationToken>()))
              .Callback(() => authorization.Add("second")).Throws(new PermissionDeniedException());
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        transport.Setup(value => value.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
                 .Callback((PushAttempt attempt, CancellationToken _) => sent.Add(attempt))
                 .ReturnsAsync(new TransportResult(TransportStatus.Accepted));

        await using var host = await SqliteScheduleHarness.CreateAsync(clock, services => {
            services.AddKeyedSingleton("first", transport.Object);
            services.AddKeyedSingleton("second", transport.Object);
            services.AddKeyedSingleton("first", allowed.Object);
            services.AddKeyedSingleton("second", denied.Object);
        });
        var first = await EnrollAsync(host.Services, "users/merchant", "first", "a");
        var second = await EnrollAsync(host.Services, "users/merchant", "second", "b");
        await using var scope = host.Services.CreateAsyncScope();
        var wire = new SendPushWireRequest {
            Id = "one-provider",
            Mode = "scheduled",
            At = due,
            Content = new(PushConstants.Content.Bytes, PushConstants.MediaTypes.OctetStream, [1]),
            Target = new("fixed", Endpoints: [new(first.Reference, first.Version), new(second.Reference, second.Version)]),
        };

        var accepted = Assert.IsType<PushAccepted>(await scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
            .SendAsync<SendPushControlRequest, PushResult>(new(Principal(), wire, Now)));

        Assert.Equal(["first", "second"], authorization);
        Assert.Equal(due.UtcDateTime, accepted.Operation.Metadata?.StartTime);
        Assert.Empty(sent);
        clock.Set(due);
        await host.Dispatcher.DispatchPendingAsync(default);
        Assert.Equal(first, Assert.Single(sent).Delivery.Endpoint);
    }

    [Fact]
    public async Task Receiving_Side_Control_Requests_Execute_Locally_Without_Calling_Public_Dispatcher() {
        var outbound  = new Mock<IRequestDispatcher>(MockBehavior.Strict);
        var principal = Principal();
        var transport = new Mock<IPushTransport>();
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync(new TransportResult(TransportStatus.Accepted));

        await using var host = await CustomPushSubscriptionShould.Host.CreateAsync(false, services => {
            services.AddKeyedSingleton("receiver", transport.Object);
            services.AddKeyedSingleton<IPushControlPolicy>("receiver", new AllowAllSendPolicy());
            services.AddKeyedSingleton<IPushSubscriptionControlPolicy>("webpush", new AllowAllSubPolicy());
            services.AddKeyedSingleton<IPushSubscriptionControlPolicy>("receiver", new AllowAllSubPolicy());
            services.AddSingleton(outbound.Object);
        });
        using var scope = host.Services.CreateScope();
        var executor = scope.ServiceProvider.GetRequiredService<IRequestExecutor>();

        async Task<PushSubscriptionInfo> CreateAsync(string provider, string key) =>
            Assert.IsType<PushSubscriptionInfo>(await executor.StartAsync<CreatePushControlRequest, PushSubscriptionInfo?>(
                new(principal, provider, key), scope.ServiceProvider, default));

        Task<PushSubscriptionPage<PushSubscriptionInfo>> ListAsync(string? token = null) =>
            executor.StartAsync<ListPushControlRequest, PushSubscriptionPage<PushSubscriptionInfo>>(
                new(principal, "webpush", 1, token), scope.ServiceProvider, default);

        var created = await CreateAsync("webpush", "endpoint-1");
        var sibling = await CreateAsync("webpush", "endpoint-2");
        var receiver = await CreateAsync("receiver", "endpoint-3");
        var first = await ListAsync();
        var second = await ListAsync(Assert.IsType<string>(first.NextPageToken));
        var entries = new[] { Assert.Single(first.Subscriptions), Assert.Single(second.Subscriptions) };
        Assert.Equal("customPushSubscriptions/custom-1", created.CanonicalName);
        Assert.Equal(created.BindingVersion, Assert.Single(entries, row => row.CanonicalName == created.CanonicalName).BindingVersion);
        Assert.Equal(sibling.BindingVersion, Assert.Single(entries, row => row.CanonicalName == sibling.CanonicalName).BindingVersion);
        Assert.Null(second.NextPageToken);

        await executor.StartAsync<DeletePushControlRequest, Unit>(
            new(principal, created.CanonicalName, created.BindingVersion, created.Timestamp), scope.ServiceProvider, default);
        Assert.Equal(sibling.CanonicalName, Assert.Single((await ListAsync()).Subscriptions).CanonicalName);

        var wire = new SendPushWireRequest {
            Id        = "local-1",
            Mode      = "immediate",
            Content   = new(PushConstants.Content.Json, PushConstants.MediaTypes.Json, "{\"ok\":true}"u8.ToArray()),
            Target    = new("fixed", Endpoints: [new(Assert.IsType<string>(receiver.CanonicalName), receiver.BindingVersion)]),
        };
        var sent = Assert.IsType<PushExecuted>(await executor.StartAsync<SendPushControlRequest, PushResult>(
            new(principal, wire, Now), scope.ServiceProvider, default));
        Assert.Equal(TransportStatus.Accepted, Assert.Single(sent.Report.Outcomes).Result.Status);

        transport.Verify(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()), Times.Once);
        outbound.VerifyNoOtherCalls();
    }

    private static ClaimsPrincipal Principal() => new(new ClaimsIdentity([new Claim("sub", "owners/one")], "Test"));

    private static ServiceProvider Services((string Provider, IPushTransport Transport)[] transports, Action<IServiceCollection>? configure = null) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new FixedTime(Now));
        foreach (var (provider, transport) in transports) {
            services.AddKeyedSingleton(provider, transport);
        }

        services.AddSchemataPush();
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private sealed class FixedTime(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class AllowAllSendPolicy : IPushControlPolicy
    {
        public ValueTask AuthorizeAsync(ClaimsPrincipal? principal, SendPushRequest request, CancellationToken ct = default) =>
            ValueTask.CompletedTask;
    }

    private sealed class AllowAllSubPolicy : IPushSubscriptionControlPolicy
    {
        public ValueTask AuthorizeCreateAsync(
            ClaimsPrincipal?                      principal,
            string                                owner,
            string                                providerKey,
            IReadOnlyDictionary<string, string?>? metadata,
            CancellationToken                     ct = default
        ) => ValueTask.CompletedTask;
    }
}
