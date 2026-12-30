using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using Schemata.Push.Foundation.Jobs;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;
using Xunit;
using static Schemata.Push.Foundation.Integration.Tests.Fixtures.PushSchedulingFixture;

namespace Schemata.Push.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class PushSubmissionShould
{
    private static readonly DateTimeOffset Now = new(2026, 7, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly Guid Version = Guid.Parse("d794b730-9fbd-4fb7-aa84-41b7d5e41c83");

    [Theory]
    [InlineData("empty-fixed")]
    [InlineData("empty-reference")]
    [InlineData("empty-version")]
    [InlineData("conflicting-version")]
    [InlineData("blank-fixed-topic")]
    [InlineData("blank-recipient-topic")]
    [InlineData("blank-channel-topic")]
    [InlineData("blank-required-topic")]
    public async Task Invalid_Targets_Do_Not_Create_A_Queued_Execution(string input) {
        var exact = new SubscriptionRef("pushSubscriptions/desk", Version);
        PushTarget target = input switch {
            "empty-fixed"           => new FixedTarget([]),
            "empty-reference"       => new FixedTarget([exact with { Subscription = string.Empty }]),
            "empty-version"         => new FixedTarget([exact with { BindingVersion = Guid.Empty }]),
            "conflicting-version"   => new FixedTarget([exact, exact with { BindingVersion = Guid.Parse("ee88d271-6eab-479b-a061-0eb52c849151") }]),
            "blank-fixed-topic"     => new FixedTarget([exact], " "),
            "blank-recipient-topic" => new RecipientTarget("groups/ops", ""),
            "blank-channel-topic"   => new ChannelTarget("ops", "\t"),
            "blank-required-topic"  => new TopicTarget(" "),
            _                       => throw new ArgumentOutOfRangeException(nameof(input)),
        };
        await using var harness = await SqliteScheduleHarness.CreateAsync(Now);
        await using var scope = harness.Services.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();

        await Assert.ThrowsAsync<InvalidArgumentException>(() => push.EnqueueAsync(Message(target)).AsTask());

        var database = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
        Assert.Empty(await database.Executions.AsNoTracking().ToArrayAsync());
    }

    [Fact]
    public async Task Broadcast_And_Unknown_Custom_Kind_Cannot_Enqueue_Without_Their_Extensions() {
        await using var harness = await SqliteScheduleHarness.CreateAsync(Now);
        await using var scope = harness.Services.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();

        await Assert.ThrowsAsync<PermissionDeniedException>(() => push.EnqueueAsync(Message(new BroadcastTarget())).AsTask());
        await Assert.ThrowsAsync<InvalidArgumentException>(() => push.EnqueueAsync(Message(new CustomTarget("unregistered", new Dictionary<string, string?>()))).AsTask());

        var database = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
        Assert.Empty(await database.Executions.AsNoTracking().ToArrayAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Selects_Exact_Recipient_Explicit_Channel_Explicit_Topic_And_Unique_Fixed_Binding(bool linq) {
        var attempts = new List<PushAttempt>();
        await using var host = await CustomPushSubscriptionShould.Host.CreateAsync(linq, services => {
            services.AddKeyedSingleton<IPushTransport>("managed", new RecordingTransport(attempts));
            services.AddKeyedScoped<IPushTransport>("unmatched", (_, _) => throw new InvalidOperationException("A provider without candidates must stay inactive."));
            services.AddSingleton<IPushSubscriptionMembershipPolicy, AllowMembership>();
            services.AddKeyedSingleton<IPushRegistrationValidator, Enrollment>("managed");
        });

        await using var registration = host.Services.CreateAsyncScope();
        var manager = registration.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
        async Task<SchemataPushSubscription> EnrollAsync(string owner, string key, string[] channels, string[] topics) =>
            Assert.IsAssignableFrom<SchemataPushSubscription>(await manager.AddAsync(owner, "managed", key,
                registration: new(new("https://push.example.test/" + key), channels, topics)));
        var group = await EnrollAsync("groups/ops", "group", [], []);
        var channel = await EnrollAsync("users/member", "channel", ["ops"], []);
        var topic = await EnrollAsync("users/member", "topic", [], ["ops"]);
        await EnrollAsync("users/member", "near-miss", ["ops-2"], ["OPS"]);
        Assert.IsAssignableFrom<SchemataPushSubscription>(await manager.AddAsync("users/member", "managed", "browser",
            new() { ["managed.browser"] = "ops" }, registration: new(new("https://push.example.test/browser"))));

        await using var delivery = host.Services.CreateAsyncScope();
        var push = delivery.ServiceProvider.GetRequiredService<IPushService>();
        var exact = new SubscriptionRef(Assert.IsType<string>(group.CanonicalName), group.BindingVersion);
        foreach (var (target, expected, expectedTopic) in new (PushTarget, SchemataPushSubscription, string?)[] {
            (new RecipientTarget("groups/ops", "ops"), group, "ops"),
            (new ChannelTarget("ops", "different.topic"), channel, "different.topic"),
            (new TopicTarget("ops"), topic, "ops"),
            (new FixedTarget([exact, exact], "unsubscribed"), group, "unsubscribed"),
            (new FixedTarget([exact]), group, null),
        }) {
            var result = Assert.IsType<PushExecuted>(await push.SendAsync(Message(target)));
            Assert.Equal(PushSummary.AllAccepted, result.Report.Summary);
            var outcome = Assert.Single(result.Report.Outcomes);
            Assert.Equal((expected.CanonicalName, expected.BindingVersion), (outcome.Endpoint.Reference, outcome.Endpoint.Version));
            var attempt = Assert.Single(attempts);
            Assert.Equal((outcome.Endpoint, expectedTopic), (attempt.Delivery.Endpoint, attempt.Delivery.Topic));
            attempts.Clear();
        }
    }

    private static PushNotification Message(PushTarget target) =>
        new("p03-1", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "hello"u8), target, PushOptions.Default);

    private sealed class RecordingTransport(List<PushAttempt> attempts) : IPushTransport
    {
        public ValueTask<TransportResult> TrySendAsync(PushAttempt attempt, CancellationToken ct = default) {
            attempts.Add(attempt);
            return ValueTask.FromResult(new TransportResult(TransportStatus.Accepted));
        }
    }

    private sealed class Enrollment : IPushRegistrationValidator
    {
        public void Validate(string providerKey, PushBindingMaterial binding, IReadOnlyDictionary<string, string?>? metadata) { }
    }

    private sealed class AllowMembership : IPushSubscriptionMembershipPolicy
    {
        public ValueTask AuthorizeJoinAsync(System.Security.Claims.ClaimsPrincipal? principal, string owner, string provider,
            IReadOnlyList<string> channels, IReadOnlyList<string> topics, CancellationToken ct = default) => ValueTask.CompletedTask;
    }
}
