using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;
using Schemata.Scheduling.Skeleton;
using Xunit;
using static Schemata.Push.Foundation.Integration.Tests.Fixtures.PushSchedulingFixture;

namespace Schemata.Push.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class PushAudienceShould
{
    private const string User = "users/one";
    private const string App = "apps/desk";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Select_Exact_Active_Audience_Before_Activating_Only_Matching_Providers(bool linq) {
        var activations = new List<string>();
        var attempts = new List<PushAttempt>();
        await using var host = await CustomPushSubscriptionShould.Host.CreateAsync(linq, services => {
            UseProvider(services, "browser", activations, Record);
            UseProvider(services, "webhook", activations, Record);
            UseProvider(services, "unrelated", activations, Record);
        });
        var firefox = await AddAsync(host.Services, User, "browser", "firefox", ["ops"], browser: "Mozilla");
        var edge = await AddAsync(host.Services, User, "browser", "edge", ["ops-2"], ["ops"], "MsEdge");
        var removed = await AddAsync(host.Services, User, "browser", "old", ["ops"]);
        var appBrowser = await AddAsync(host.Services, App, "browser", "browser", ["OPS"]);
        var appWebhook = await AddAsync(host.Services, App, "webhook", "webhook", ["ops"], ["ops"]);
        var group = await AddAsync(host.Services, "groups/ops", "webhook", "group");
        _ = await AddAsync(host.Services, "users/other", "unrelated", "other", ["ops-2"]);
        await WithManagerAsync(host.Services, async manager => {
            await manager.RemoveAsync(User, removed.CanonicalName!, removed.BindingVersion, removed.Timestamp);
            return true;
        });

        await Sent(new RecipientTarget(User, "never-subscribed"), ["browser"], firefox, edge);
        Assert.All(attempts, attempt => Assert.Equal("never-subscribed", attempt.Delivery.Topic));
        await Sent(new RecipientTarget(App), ["browser", "webhook"], appBrowser, appWebhook);
        await Sent(new RecipientTarget("groups/ops"), ["webhook"], group);
        await Sent(new ChannelTarget("ops", "never-subscribed"), ["browser", "webhook"], firefox, appWebhook);
        await Sent(new TopicTarget("ops"), ["browser", "webhook"], edge, appWebhook);
        await Sent(new FixedTarget([new(firefox.CanonicalName!, firefox.BindingVersion),
                                    new(appWebhook.CanonicalName!, appWebhook.BindingVersion)], "never-subscribed"),
            ["browser", "webhook"], firefox, appWebhook);
        await Sent(new ChannelTarget("Mozilla"), []);

        ValueTask<TransportResult> Record(PushAttempt attempt, CancellationToken ct) {
            attempts.Add(attempt);
            return ValueTask.FromResult(new TransportResult(TransportStatus.Accepted));
        }

        async Task Sent(PushTarget target, string[] expectedProviders, params SchemataPushSubscription[] expected) {
            activations.Clear();
            attempts.Clear();
            await using var scope = host.Services.CreateAsyncScope();
            var push = scope.ServiceProvider.GetRequiredService<IPushService>();
            var report = Assert.IsType<PushExecuted>(await push.SendAsync(Message(target))).Report;
            Assert.Equal(expected.Length == 0 ? PushSummary.Unmatched : PushSummary.AllAccepted, report.Summary);
            Assert.Equal(expectedProviders.Order(), activations.Order());
            Assert.Equal(expected.Select(row => (row.CanonicalName, row.BindingVersion)).Order(),
                attempts.Select(attempt => ((string?)attempt.Delivery.Endpoint.Reference, attempt.Delivery.Endpoint.Version)).Order());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_Changes_At_First_Execution_And_Recheck_Original_Membership_On_Retry(bool rejoin) {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 8, 1, 10, 0, 0, TimeSpan.Zero));
        var activations = new List<string>();
        var attempts = new List<PushAttempt>();
        await using var host = await SqliteScheduleHarness.CreateAsync(clock, services => {
            UseProvider(services, "browser", activations, (attempt, _) => {
                attempts.Add(attempt);
                return ValueTask.FromResult(new TransportResult(attempt.Number == 1
                    ? TransportStatus.TransientFailure : TransportStatus.Accepted));
            });
            var retry = new Mock<IPushRetryPolicy>(MockBehavior.Strict);
            retry.Setup(policy => policy.GetRetry(It.IsAny<PushAttempt>(), It.IsAny<TransportResult>()))
                 .Returns(() => new PushRetry(2, clock.GetUtcNow().AddMinutes(1)));
            services.AddKeyedSingleton("browser", retry.Object);
        });
        var departing = await AddAsync(host.Services, User, "browser", "leaves", ["ops"]);
        var joining = await AddAsync(host.Services, User, "browser", "joins");
        var newcomer = await AddAsync(host.Services, User, "browser", "newcomer");
        var push = host.Services.GetRequiredService<IPushService>();
        var accepted = Assert.IsType<PushAccepted>(await push.ScheduleAsync(Message(new ChannelTarget("ops", "order.ready")),
            clock.GetUtcNow().AddMinutes(1)));
        Assert.Empty(activations);

        await ChangeChannelAsync(host.Services, departing, departing.Timestamp, join: false);
        var joined = await ChangeChannelAsync(host.Services, joining, joining.Timestamp, join: true);
        clock.Advance(TimeSpan.FromMinutes(1));
        await host.Dispatcher.DispatchPendingAsync(CancellationToken.None);
        Assert.Equal((joining.CanonicalName, "order.ready", 1), Describe(Assert.Single(attempts)));
        var initial = Assert.Single((await ReadReportAsync(accepted.Operation.CanonicalName!)).Outcomes);
        Assert.Equal(TransportStatus.TransientFailure, initial.Result.Status);
        Assert.NotNull(initial.Retry);

        var left = await ChangeChannelAsync(host.Services, joining, joined.Timestamp, join: false);
        await ChangeChannelAsync(host.Services, newcomer, newcomer.Timestamp, join: true);
        if (rejoin) await ChangeChannelAsync(host.Services, joining, left.Timestamp, join: true);
        activations.Clear();
        clock.Advance(TimeSpan.FromMinutes(1));
        await host.Dispatcher.DispatchPendingAsync(CancellationToken.None);
        var retryOutcome = Assert.Single((await ReadReportAsync(initial.Retry.CanonicalName!)).Outcomes);
        Assert.Equal(joining.BindingVersion, retryOutcome.Endpoint.Version);
        Assert.Equal(rejoin ? TransportStatus.Accepted : TransportStatus.Revoked, retryOutcome.Result.Status);
        if (rejoin) {
            Assert.Collection(attempts,
                first => Assert.Equal((joining.CanonicalName, "order.ready", 1), Describe(first)),
                second => Assert.Equal((joining.CanonicalName, "order.ready", 2), Describe(second)));
        } else {
            Assert.Single(attempts);
            Assert.Null(retryOutcome.Attempt);
            Assert.Empty(activations);
        }

        async Task<PushReport> ReadReportAsync(string operationName) {
            var operation = await host.Services.GetRequiredService<IOperationService>().GetAsync(operationName);
            Assert.NotNull(operation);
            Assert.True(operation.Done);
            var options = host.Services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
            return Assert.IsType<PushReport>(JsonSerializer.Deserialize<PushReport>(operation.Response!.Output!, options));
        }

        static (string?, string?, int) Describe(PushAttempt attempt) =>
            (attempt.Delivery.Endpoint.Reference, attempt.Delivery.Topic, attempt.Number);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Changes_Committed_During_An_Earlier_Send_Do_Not_Activate_A_Revoked_Sibling(bool rebind) {
        var activations = new List<string>();
        var sends = new List<PushAttempt>();
        Func<CancellationToken, Task>? changeSibling = null;
        await using var host = await CustomPushSubscriptionShould.Host.CreateAsync(false, services => {
            UseProvider(services, "first", activations, async (attempt, ct) => {
                sends.Add(attempt);
                await changeSibling!(ct);
                return new(TransportStatus.Accepted);
            });
            UseProvider(services, "later", activations, (attempt, _) => {
                sends.Add(attempt);
                return ValueTask.FromResult(new TransportResult(TransportStatus.Accepted));
            });
        });
        var first = await AddAsync(host.Services, User, "first", "first", ["ops"]);
        var later = await AddAsync(host.Services, User, "later", "later", ["ops"]);
        changeSibling = async ct => {
            if (rebind) {
                await WithManagerAsync(host.Services, async manager => await manager.RebindAsync(User, later.CanonicalName!,
                    later.BindingVersion, later.Timestamp, new(new("https://other.example.test/")), ct: ct));
            } else {
                await ChangeChannelAsync(host.Services, later, later.Timestamp, join: false);
            }
        };
        await using var scope = host.Services.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();
        var result = Assert.IsType<PushExecuted>(await push.SendAsync(Message(rebind
            ? new FixedTarget([new(first.CanonicalName!, first.BindingVersion), new(later.CanonicalName!, later.BindingVersion)])
            : new ChannelTarget("ops"))));
        Assert.Equal("first", Assert.Single(activations));
        Assert.Equal(first.CanonicalName, Assert.Single(sends).Delivery.Endpoint.Reference);
        var second = Assert.Single(result.Report.Outcomes, outcome => outcome.Endpoint.Reference == later.CanonicalName);
        Assert.Equal(later.BindingVersion, second.Endpoint.Version);
        Assert.Equal(TransportStatus.Revoked, second.Result.Status);
        Assert.Null(second.Attempt);
    }

    [Fact]
    public async Task Summarize_An_Empty_Topic_And_Channel_Delivery_Across_Providers() {
        var activations = new List<string>();
        var firstStatus = TransportStatus.Accepted;
        var secondStatus = TransportStatus.Accepted;
        await using var host = await CustomPushSubscriptionShould.Host.CreateAsync(false, services => {
            UseProvider(services, "first", activations, (_, _) => ValueTask.FromResult(new TransportResult(firstStatus)));
            UseProvider(services, "second", activations, (_, _) => ValueTask.FromResult(new TransportResult(secondStatus)));
        });
        var first = await AddAsync(host.Services, User, "first", "shared-key", ["native"]);
        var second = await AddAsync(host.Services, User, "second", "shared-key", ["native"]);
        await AddAsync(host.Services, User, "second", "outsider", ["different"], ["different"]);
        await using var scope = host.Services.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();

        var unmatched = Assert.IsType<PushExecuted>(await push.SendAsync(Message(new TopicTarget("empty")))).Report;
        Assert.Equal(PushSummary.Unmatched, unmatched.Summary);
        Assert.Empty(unmatched.Outcomes);
        Assert.Empty(activations);

        await AssertChannelAsync(PushSummary.AllAccepted);
        secondStatus = TransportStatus.Rejected;
        await AssertChannelAsync(PushSummary.PartialFailure);
        firstStatus = TransportStatus.Expired;
        await AssertChannelAsync(PushSummary.AllFailed);

        async Task AssertChannelAsync(PushSummary summary) {
            var report = Assert.IsType<PushExecuted>(await push.SendAsync(Message(new ChannelTarget("native")))).Report;
            Assert.Equal(summary, report.Summary);
            Assert.Collection(report.Outcomes,
                outcome => Assert.Equal((first.CanonicalName, first.BindingVersion, firstStatus),
                    (outcome.Endpoint.Reference, outcome.Endpoint.Version, outcome.Result.Status)),
                outcome => Assert.Equal((second.CanonicalName, second.BindingVersion, secondStatus),
                    (outcome.Endpoint.Reference, outcome.Endpoint.Version, outcome.Result.Status)));
        }
    }

    private static PushNotification Message(PushTarget target) =>
        new("audience", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "hello"u8), target, PushOptions.Default);

    private static void UseProvider(IServiceCollection services, string provider, List<string> activations,
                                    Func<PushAttempt, CancellationToken, ValueTask<TransportResult>> send) {
        services.AddKeyedSingleton(provider, Mock.Of<IPushRegistrationValidator>());
        var memberships = new Mock<IPushSubscriptionMembershipPolicy>();
        memberships.Setup(policy => policy.AuthorizeJoinAsync(It.IsAny<ClaimsPrincipal?>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<IReadOnlyList<string>>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).Returns(ValueTask.CompletedTask);
        services.AddSingleton(memberships.Object);
        services.AddKeyedScoped<IPushTransport>(provider, (_, _) => {
            activations.Add(provider);
            var transport = new Mock<IPushTransport>(MockBehavior.Strict);
            transport.Setup(value => value.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>())).Returns(send);
            return transport.Object;
        });
    }

    private static Task<SchemataPushSubscription> AddAsync(IServiceProvider services, string owner, string provider, string key,
        string[]? channels = null, string[]? topics = null, string? browser = null) => WithManagerAsync(services, async manager =>
        Assert.IsAssignableFrom<SchemataPushSubscription>(await manager.AddAsync(owner, provider, key,
            browser is null ? null : new() { ["browser.origin"] = browser },
            registration: new(new("https://same.example.test/"), channels, topics))));

    private static Task<PushSubscriptionInfo> ChangeChannelAsync(IServiceProvider services, SchemataPushSubscription row,
        Guid timestamp, bool join) => WithManagerAsync(services, async manager => {
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", User)], "test"));
        return join
            ? await manager.JoinChannelAsync(caller, row.CanonicalName!, row.BindingVersion, timestamp, "ops")
            : await manager.LeaveChannelAsync(caller, row.CanonicalName!, row.BindingVersion, timestamp, "ops");
    });

    private static async Task<T> WithManagerAsync<T>(IServiceProvider services, Func<IPushSubscriptionManager, Task<T>> action) {
        await using var scope = services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>());
    }
}
