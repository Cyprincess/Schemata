using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Push.CloudEvents.Http.WebHooks;
using Schemata.Push.CloudEvents.Tests;
using Schemata.Push.Foundation;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Tests.Fixtures;
using Xunit;

namespace Schemata.Push.CloudEvents.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class CloudEventsWebHooksShould
{
    private const string Origin = "sender.example.test";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Release_The_Only_Slot_For_Options_And_Consume_The_Last_Allowance_Once() {
        var methods = new ConcurrentQueue<string>();
        await using var peer = await CloudEventHttpPeer.StartAsync(context => {
            methods.Enqueue(context.Request.Method);
            Assert.Equal(Origin, context.Request.Headers["WebHook-Request-Origin"].ToString());
            if (HttpMethods.IsOptions(context.Request.Method)) {
                Assert.False(context.Request.Headers.ContainsKey("Authorization"));
                context.Response.Headers["WebHook-Allowed-Origin"] = Origin;
                context.Response.Headers["WebHook-Allowed-Rate"] = "1";
            } else {
                Assert.Equal("Bearer original", context.Request.Headers.Authorization.ToString());
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        using var http = peer.CreateClient([peer.Address], new PushHttpOptions { MaxConcurrentRequests = 1 });
        await using var host = await HostAsync(http);
        var endpoint = await EnrollAsync(host, peer.Address, "first-send");

        var accepted = await SendAsync(host, endpoint);
        var denied = await SendAsync(host, endpoint);

        Assert.Equal(TransportStatus.Accepted, accepted.Result.Status);
        Assert.Equal(1, accepted.Attempt);
        Assert.Equal("webhooks.rate_limited", Assert.IsType<PushNotSent>(denied.Result).Reason);
        Assert.Null(denied.Attempt);
        Assert.Null(denied.StartedAt);
        Assert.Equal(["OPTIONS", "POST"], methods.ToArray());
    }

    [Fact]
    public async Task Two_Scopes_Compete_For_The_Last_Allowance_And_The_Same_Callback() {
        var posts = 0;
        string? challenge = null;
        await using var peer = await CloudEventHttpPeer.StartAsync(context => {
            if (HttpMethods.IsOptions(context.Request.Method)) {
                challenge = new Uri(context.Request.Headers["WebHook-Request-Callback"].ToString()).Segments[^1];
            } else {
                Interlocked.Increment(ref posts);
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        using var http = peer.CreateClient([peer.Address]);
        await using var host = await HostAsync(http, callback: new Uri("https://sender.example.test/callback/"));
        var endpoint = await EnrollAsync(host, peer.Address, "registration");
        await using var scope = host.Services.CreateAsyncScope();
        var consent = scope.ServiceProvider.GetRequiredService<WebHookConsent>();
        Assert.Equal(WebHookConsentOutcome.Pending, await consent.VerifyAsync(endpoint));
        Assert.Equal("webhooks.consent_required", (await SendAsync(host, endpoint)).Result.Reason);
        Assert.NotNull(challenge);

        var applied = await Task.WhenAll(Task.Run(() => CallbackAsync(host, challenge)), Task.Run(() => CallbackAsync(host, challenge)));
        Assert.Single(applied, value => value);
        var outcomes = await Task.WhenAll(Task.Run(() => SendAsync(host, endpoint)), Task.Run(() => SendAsync(host, endpoint)));
        Assert.Single(outcomes, outcome => outcome.Result.Status == TransportStatus.Accepted);
        var denied = Assert.Single(outcomes, outcome => outcome.Result is PushNotSent);
        Assert.Equal("webhooks.rate_limited", denied.Result.Reason);
        Assert.Null(denied.Attempt);
        Assert.Equal(1, posts);
    }

    [Theory]
    [InlineData(false, "first-send")]
    [InlineData(true, "first-send")]
    [InlineData(true, "approved")]
    public async Task Busy_Capacity_Or_An_Elapsed_Deadline_Does_Not_Consume_Quota_Or_Consent(bool expires, string mode) {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var methods = new ConcurrentQueue<string>();
        await using var peer = await CloudEventHttpPeer.StartAsync(async context => {
            if (context.Request.Path == "/occupied") {
                entered.TrySetResult();
                await release.Task.WaitAsync(context.RequestAborted);
            } else {
                methods.Enqueue(context.Request.Method);
                context.Response.Headers["WebHook-Allowed-Origin"] = Origin;
                context.Response.Headers["WebHook-Allowed-Rate"] = "1";
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        var clock = new MutableTime();
        var blockerUri = new Uri(peer.Address, "/occupied");
        using var http = peer.CreateClient([peer.Address, blockerUri], new PushHttpOptions {
            MaxConcurrentRequests = 1,
            ConcurrencyAcquireTimeout = expires ? Wait : TimeSpan.Zero,
        });
        using var observed = new ObservedHandler(http);
        await using var host = await HostAsync(observed, clock);
        var endpoint = await EnrollAsync(host, peer.Address, mode, rate: "1");
        using var blockerClient = new HttpClient(http, disposeHandler: false);
        using var blocker = new HttpRequestMessage(HttpMethod.Get, blockerUri);
        var occupying = blockerClient.SendAsync(blocker);
        try {
            await entered.Task.WaitAsync(Wait);
            var delivery = SendAsync(host, endpoint, TimeSpan.FromMinutes(1));
            await observed.Entered.Task.WaitAsync(Wait);
            if (expires) {
                Assert.False(delivery.IsCompleted);
                clock.Advance(TimeSpan.FromMinutes(1));
                release.TrySetResult();
            }
            var outcome = await delivery.WaitAsync(Wait);
            var refused = Assert.IsType<PushNotSent>(outcome.Result);
            Assert.Equal(expires ? TransportStatus.Expired : TransportStatus.TransientFailure, refused.Status);
            Assert.Equal(expires ? CloudEventsConstants.Expired : "concurrency_limit_exceeded", refused.Reason);
            Assert.Null(outcome.Attempt);
            Assert.Null(outcome.StartedAt);
            Assert.Empty(methods);
        } finally {
            release.TrySetResult();
            using var ignored = await occupying;
        }
        Assert.Equal(TransportStatus.Accepted, (await SendAsync(host, endpoint)).Result.Status);
        Assert.Equal(mode == "first-send" ? ["OPTIONS", "POST"] : new[] { "POST" }, methods.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Decline_When_Preparing_The_Post_Expires_Or_Fails_To_Reserve_Quota(bool expires) {
        var sends = 0;
        var fail = true;
        var clock = new MutableTime();
        await using var peer = await CloudEventHttpPeer.StartAsync(context => {
            Interlocked.Increment(ref sends);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        using var http = peer.CreateClient([peer.Address]);
        var credentials = new Mock<IWebHookCredentials>(MockBehavior.Strict);
        credentials.Setup(source => source.GetAsync(It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => {
                if (fail && expires) clock.Advance(TimeSpan.FromMinutes(1));
                return new WebHookToken.Header("Bearer", "external-credential");
            });
        var update = new Mock<IRepositoryUpdateAdvisor<SchemataPushSubscription>>();
        update.Setup(advisor => advisor.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<IRepository<SchemataPushSubscription>>(),
                It.IsAny<SchemataPushSubscription>(), It.IsAny<MutationOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() => fail && !expires ? Task.FromException<AdviseResult>(new InvalidOperationException("Reservation write failed"))
                : Task.FromResult(AdviseResult.Continue));
        await using var host = await HostAsync(http, clock, configure: services => {
            services.AddSingleton(credentials.Object);
            services.AddSingleton(update.Object);
        });
        var endpoint = await EnrollAsync(host, peer.Address, "approved", rate: "1");

        var refused = await SendAsync(host, endpoint, TimeSpan.FromMinutes(1));
        Assert.Equal(expires ? TransportStatus.Expired : TransportStatus.Rejected, Assert.IsType<PushNotSent>(refused.Result).Status);
        Assert.Equal(expires ? CloudEventsConstants.Expired : "webhooks.admission_failed", refused.Result.Reason);
        Assert.Null(refused.Attempt);
        Assert.Null(refused.StartedAt);
        Assert.Equal(0, sends);

        fail = false;
        Assert.Equal(TransportStatus.Accepted, (await SendAsync(host, endpoint)).Result.Status);
        Assert.Equal(1, sends);
    }

    [Fact]
    public async Task Read_The_Rotated_Token_After_Waiting_Without_Rebinding_The_Endpoint() {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokens = new ConcurrentQueue<string>();
        await using var peer = await CloudEventHttpPeer.StartAsync(async context => {
            if (context.Request.Path == "/occupied") {
                entered.TrySetResult();
                await release.Task.WaitAsync(context.RequestAborted);
            } else {
                tokens.Enqueue(context.Request.Headers.Authorization.ToString());
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        var blockerUri = new Uri(peer.Address, "/occupied");
        using var http = peer.CreateClient([peer.Address, blockerUri], new PushHttpOptions {
            MaxConcurrentRequests = 1, ConcurrencyAcquireTimeout = Wait,
        });
        using var observed = new ObservedHandler(http);
        await using var host = await HostAsync(observed);
        var endpoint = await EnrollAsync(host, peer.Address, "approved");
        using var blockerClient = new HttpClient(http, disposeHandler: false);
        using var blocker = new HttpRequestMessage(HttpMethod.Get, blockerUri);
        var occupying = blockerClient.SendAsync(blocker);
        try {
            await entered.Task.WaitAsync(Wait);
            var pending = SendAsync(host, endpoint);
            await observed.Entered.Task.WaitAsync(Wait);
            await using var scope = host.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var row = await services.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint);
            Assert.NotNull(row);
            var rotated = await services.GetRequiredService<IPushSubscriptionManager>().RotateAsync("users/alice", endpoint.Reference,
                endpoint.Version, row.Timestamp, new(peer.Address.OriginalString, new() { ["authorization"] = "Bearer rotated" }));
            Assert.Equal(endpoint.Version, rotated.BindingVersion);
            release.TrySetResult();
            Assert.Equal(TransportStatus.Accepted, (await pending.WaitAsync(Wait)).Result.Status);
            Assert.Equal("Bearer rotated", Assert.Single(tokens));
        } finally {
            release.TrySetResult();
            using var ignored = await occupying;
        }
    }

    [Theory]
    [InlineData("replacement", TransportStatus.Revoked)]
    [InlineData("origin", TransportStatus.Revoked)]
    [InlineData("extension", TransportStatus.Revoked)]
    [InlineData("leave", TransportStatus.Revoked)]
    [InlineData("revoke-egress", TransportStatus.Rejected)]
    public async Task Changes_While_Waiting_For_Capacity_Prevent_Any_Network_Attempt(string reason, TransportStatus expected) {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = 0;
        await using var peer = await CloudEventHttpPeer.StartAsync(async context => {
            if (context.Request.Path == "/occupied") {
                entered.TrySetResult();
                await release.Task.WaitAsync(context.RequestAborted);
            } else Interlocked.Increment(ref sends);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        var blockerUri = new Uri(peer.Address, "/occupied");
        var policy = new PushDestinationPolicy().AllowInternalDestination(peer.Address.Host, peer.Address.Port, IPAddress.Loopback)
            .AllowDestination(peer.Address).AllowDestination(blockerUri);
        using var http = peer.CreateClient([peer.Address, blockerUri], new PushHttpOptions {
            MaxConcurrentRequests = 1, ConcurrencyAcquireTimeout = Wait,
        }, policy);
        using var observed = new ObservedHandler(http);
        await using var host = await HostAsync(observed);
        var endpoint = await EnrollAsync(host, peer.Address, "approved", ["ops"]);
        using var blockerClient = new HttpClient(http, disposeHandler: false);
        using var blocker = new HttpRequestMessage(HttpMethod.Get, blockerUri);
        var occupying = blockerClient.SendAsync(blocker);
        try {
            await entered.Task.WaitAsync(Wait);
            var pending = SendAsync(host, endpoint, channel: "ops");
            await observed.Entered.Task.WaitAsync(Wait);
            await using var scope = host.Services.CreateAsyncScope();
            var manager = scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
            if (reason is "replacement" or "origin" or "extension") {
                var row = await scope.ServiceProvider.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint);
                Assert.NotNull(row);
                var metadata = Metadata("approved");
                if (reason == "origin") metadata["cloudevents.origin"] = "second.example.test";
                if (reason == "extension") metadata[CloudEventsConstants.RegistrationExtensions] = "industry";
                var credential = reason == "replacement" ? "Bearer replacement" : "Bearer original";
                await manager.RebindAsync("users/alice", endpoint.Reference, endpoint.Version, row.Timestamp,
                    new(new(peer.Address.OriginalString, new() { ["authorization"] = credential }), Channels: ["ops"]), metadata);
            } else if (reason == "leave") {
                var row = await scope.ServiceProvider.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint);
                Assert.NotNull(row);
                var owner = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "users/alice")], "test"));
                await manager.LeaveChannelAsync(owner, endpoint.Reference, endpoint.Version, row.Timestamp, "ops");
            } else {
                Assert.True(policy.RemoveDestination(peer.Address));
            }
            release.TrySetResult();
            var outcome = await pending.WaitAsync(Wait);
            Assert.Equal(expected, Assert.IsType<PushNotSent>(outcome.Result).Status);
            Assert.Null(outcome.Attempt);
            Assert.Null(outcome.StartedAt);
            Assert.Equal(0, sends);
        } finally {
            release.TrySetResult();
            using var ignored = await occupying;
        }
    }

    [Theory]
    [InlineData("direct", WebHookConsentOutcome.Granted)]
    [InlineData("eligible", WebHookConsentOutcome.Granted)]
    [InlineData("wrong-origin", WebHookConsentOutcome.Denied)]
    [InlineData("partial", WebHookConsentOutcome.Denied)]
    [InlineData("bad-rate", WebHookConsentOutcome.Denied)]
    [InlineData("forbidden", WebHookConsentOutcome.Denied)]
    [InlineData("redirect", WebHookConsentOutcome.Denied)]
    [InlineData("disconnect", WebHookConsentOutcome.Denied)]
    [InlineData("expired", WebHookConsentOutcome.Denied)]
    [InlineData("cancelled", WebHookConsentOutcome.Denied)]
    public async Task An_Early_Callback_Only_Authorizes_Post_After_Eligible_Options(string response, WebHookConsentOutcome expected) {
        var arrived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new MutableTime();
        await using var peer = await CloudEventHttpPeer.StartAsync(async context => {
            if (HttpMethods.IsOptions(context.Request.Method)) {
                arrived.TrySetResult(new Uri(context.Request.Headers["WebHook-Request-Callback"].ToString()).Segments[^1]);
                await finish.Task.WaitAsync(context.RequestAborted);
                if (response == "disconnect") {
                    context.Abort();
                    return;
                }
                if (response is "direct" or "wrong-origin" or "partial" or "bad-rate") {
                    context.Response.Headers["WebHook-Allowed-Origin"] = response == "wrong-origin" ? "other.example.test" : Origin;
                    if (response != "partial") context.Response.Headers["WebHook-Allowed-Rate"] = response == "bad-rate" ? "0" : "1";
                }
                if (response is "forbidden" or "redirect") {
                    context.Response.StatusCode = response == "forbidden" ? 403 : 302;
                    return;
                }
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        using var http = peer.CreateClient([peer.Address]);
        await using var host = await HostAsync(http, clock, new Uri("https://sender.example.test/callback/"));
        var endpoint = await EnrollAsync(host, peer.Address, "registration", rate: "3");
        await using var scope = host.Services.CreateAsyncScope();
        using var cancellation = new CancellationTokenSource();
        var verify = scope.ServiceProvider.GetRequiredService<WebHookConsent>().VerifyAsync(endpoint, cancellation.Token).AsTask();
        try {
            var ticket = await arrived.Task.WaitAsync(Wait);
            Assert.True(await CallbackAsync(host, ticket, new(2)));
            Assert.False(await CallbackAsync(host, ticket, new(99)));
            Assert.Equal("webhooks.consent_required", Assert.IsType<PushNotSent>((await SendAsync(host, endpoint)).Result).Reason);
            if (response == "expired") clock.Advance(TimeSpan.FromHours(1));
            if (response == "cancelled") cancellation.Cancel();
            finish.TrySetResult();
            if (response == "cancelled") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => verify);
            else Assert.Equal(expected, await verify);
            Assert.False(await CallbackAsync(host, ticket));
            var send = await SendAsync(host, endpoint);
            Assert.Equal(expected == WebHookConsentOutcome.Granted ? TransportStatus.Accepted : TransportStatus.Rejected, send.Result.Status);
            if (expected == WebHookConsentOutcome.Granted) {
                if (response == "eligible") Assert.Equal(TransportStatus.Accepted, (await SendAsync(host, endpoint)).Result.Status);
                Assert.Equal("webhooks.rate_limited", Assert.IsType<PushNotSent>((await SendAsync(host, endpoint)).Result).Reason);
            }
        } finally {
            finish.TrySetResult();
        }
    }

    [Fact]
    public async Task An_Options_Response_On_The_Old_Binding_Does_Not_Grant_Its_Replacement() {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var posts = 0;
        await using var peer = await CloudEventHttpPeer.StartAsync(async context => {
            if (HttpMethods.IsOptions(context.Request.Method)) {
                Assert.Equal(Origin, context.Request.Headers["WebHook-Request-Origin"].ToString());
                Assert.Equal("12", context.Request.Headers["WebHook-Request-Rate"].ToString());
                entered.TrySetResult();
                await release.Task.WaitAsync(context.RequestAborted);
                context.Response.Headers["WebHook-Allowed-Origin"] = Origin;
                context.Response.Headers["WebHook-Allowed-Rate"] = "6";
            } else {
                Interlocked.Increment(ref posts);
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        using var http = peer.CreateClient([peer.Address]);
        await using var host = await HostAsync(http);
        var endpoint = await EnrollAsync(host, peer.Address, "registration", rate: "12");
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var verify = services.GetRequiredService<WebHookConsent>().VerifyAsync(endpoint).AsTask();
        try {
            await entered.Task.WaitAsync(Wait);
            var row = await services.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint);
            Assert.NotNull(row);
            var rebound = await services.GetRequiredService<IPushSubscriptionManager>().RebindAsync("users/alice", endpoint.Reference,
                endpoint.Version, row.Timestamp, new(new(peer.Address.OriginalString, new() { ["authorization"] = "Bearer next" })),
                Metadata("registration", "12"));
            release.TrySetResult();
            Assert.Equal(WebHookConsentOutcome.Denied, await verify.WaitAsync(Wait));
            Assert.Null(await services.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint));
            var replacement = await SendAsync(host, endpoint with { Version = rebound.BindingVersion });
            Assert.Equal("webhooks.consent_required", Assert.IsType<PushNotSent>(replacement.Result).Reason);
            Assert.Equal(0, posts);
        } finally {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Keep_The_Consent_Origin_And_Reload_Credentials_Between_Posts(bool callback) {
        var observed = new List<(string Method, string Origin, string Authorization)>();
        string? challenge = null;
        await using var peer = await CloudEventHttpPeer.StartAsync(context => {
            observed.Add((context.Request.Method, context.Request.Headers["WebHook-Request-Origin"].ToString(),
                context.Request.Headers.Authorization.ToString()));
            if (HttpMethods.IsOptions(context.Request.Method)) {
                if (callback) challenge = new Uri(context.Request.Headers["WebHook-Request-Callback"].ToString()).Segments[^1];
                else {
                    context.Response.Headers["WebHook-Allowed-Origin"] = Origin;
                    context.Response.Headers["WebHook-Allowed-Rate"] = "12";
                }
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        using var http = peer.CreateClient([peer.Address]);
        var token = "original";
        var credentials = new Mock<IWebHookCredentials>(MockBehavior.Strict);
        credentials.Setup(source => source.GetAsync(It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new WebHookToken.Header("Bearer", token));
        await using var host = await HostAsync(http, callback: callback ? new Uri("https://sender.example.test/callback/") : null,
            configure: services => services.AddSingleton(credentials.Object));
        var endpoint = await EnrollAsync(host, peer.Address, callback ? "registration" : "first-send", rate: "12");
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (callback) {
            Assert.Equal(WebHookConsentOutcome.Pending, await services.GetRequiredService<WebHookConsent>().VerifyAsync(endpoint));
            Assert.Equal(("OPTIONS", Origin, string.Empty), Assert.Single(observed));
            Assert.True(await CallbackAsync(host, Assert.IsType<string>(challenge), new(12)));
        }
        Assert.Equal(TransportStatus.Accepted, (await SendAsync(host, endpoint)).Result.Status);
        token = "rotated";
        Assert.Equal(TransportStatus.Accepted, (await SendAsync(host, endpoint)).Result.Status);
        Assert.Equal(new[] { ("OPTIONS", Origin, string.Empty), ("POST", Origin, "Bearer original"), ("POST", Origin, "Bearer rotated") }, observed);
    }

    [Fact]
    public async Task A_Replacement_Challenge_Rejects_The_Previous_Ticket_And_Uses_The_Default_Callback_Rate() {
        var tickets = new ConcurrentQueue<string>();
        await using var peer = await CloudEventHttpPeer.StartAsync(context => {
            if (HttpMethods.IsOptions(context.Request.Method)) {
                tickets.Enqueue(new Uri(context.Request.Headers["WebHook-Request-Callback"].ToString()).Segments[^1]);
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        using var http = peer.CreateClient([peer.Address]);
        var clock = new MutableTime();
        await using var host = await HostAsync(http, clock, new Uri("https://sender.example.test/callback/"),
            services => services.Configure<WebHookConsentOptions>(options => options.CallbackDefaultRate = 2));
        var endpoint = await EnrollAsync(host, peer.Address, "registration", rate: "12");
        await using var scope = host.Services.CreateAsyncScope();
        var consent = scope.ServiceProvider.GetRequiredService<WebHookConsent>();

        Assert.Equal(WebHookConsentOutcome.Pending, await consent.VerifyAsync(endpoint));
        Assert.True(tickets.TryDequeue(out var oldTicket));
        Assert.Equal("webhooks.consent_required", Assert.IsType<PushNotSent>((await SendAsync(host, endpoint)).Result).Reason);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.False(await CallbackAsync(host, oldTicket));
        Assert.Equal(WebHookConsentOutcome.Pending, await consent.VerifyAsync(endpoint));
        var activeTicket = Assert.Single(tickets);
        Assert.False(await CallbackAsync(host, oldTicket, new(99)));
        Assert.True(await CallbackAsync(host, activeTicket));
        Assert.False(await CallbackAsync(host, activeTicket, new(99)));
        Assert.Equal(TransportStatus.Accepted, (await SendAsync(host, endpoint)).Result.Status);
        Assert.Equal(TransportStatus.Accepted, (await SendAsync(host, endpoint)).Result.Status);
        Assert.Equal("webhooks.rate_limited", Assert.IsType<PushNotSent>((await SendAsync(host, endpoint)).Result).Reason);
    }

    [Fact]
    public async Task An_Old_Callback_Cannot_Grant_Consent_For_A_New_Origin_And_Binding() {
        var tickets = new ConcurrentQueue<string>();
        await using var peer = await CloudEventHttpPeer.StartAsync(context => {
            if (HttpMethods.IsOptions(context.Request.Method)) {
                tickets.Enqueue(new Uri(context.Request.Headers["WebHook-Request-Callback"].ToString()).Segments[^1]);
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        using var http = peer.CreateClient([peer.Address]);
        await using var host = await HostAsync(http, callback: new Uri("https://sender.example.test/callback/"));
        var endpoint = await EnrollAsync(host, peer.Address, "registration");
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var consent = services.GetRequiredService<WebHookConsent>();
        Assert.Equal(WebHookConsentOutcome.Pending, await consent.VerifyAsync(endpoint));
        Assert.True(tickets.TryDequeue(out var oldTicket));
        var row = await services.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint);
        Assert.NotNull(row);
        var metadata = Metadata("registration");
        metadata["cloudevents.origin"] = "next.example.test";
        var replacement = await services.GetRequiredService<IPushSubscriptionManager>().RebindAsync("users/alice",
            endpoint.Reference, endpoint.Version, row.Timestamp, new(new(peer.Address.OriginalString, new() { ["authorization"] = "Bearer next" })), metadata);
        var next = endpoint with { Version = replacement.BindingVersion };

        Assert.False(await CallbackAsync(host, oldTicket));
        Assert.Equal("webhooks.consent_required", Assert.IsType<PushNotSent>((await SendAsync(host, next)).Result).Reason);
        Assert.Equal(WebHookConsentOutcome.Pending, await consent.VerifyAsync(next));
        Assert.True(await CallbackAsync(host, Assert.Single(tickets)));
        Assert.Equal(TransportStatus.Accepted, (await SendAsync(host, next)).Result.Status);
    }

    [Theory]
    [InlineData("120", "30", false)]
    [InlineData("30", "120", false)]
    [InlineData("invalid", "30", true)]
    [InlineData("30", "invalid", true)]
    public async Task Settle_Observed_Pauses_Using_The_Later_Lower_Bound(string first, string second, bool indefinite) {
        var arrived = new[] { new TaskCompletionSource(), new TaskCompletionSource() };
        var finish = new[] { new TaskCompletionSource(), new TaskCompletionSource() };
        var posts = 0;
        await using var peer = await CloudEventHttpPeer.StartAsync(async context => {
            var index = Interlocked.Increment(ref posts) - 1;
            if (index >= 2) return;
            arrived[index].TrySetResult();
            await finish[index].Task.WaitAsync(context.RequestAborted);
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = index == 0 ? first : second;
        });
        var clock = new MutableTime();
        using var http = peer.CreateClient([peer.Address]);
        await using var host = await HostAsync(http, clock);
        var endpoint = await EnrollAsync(host, peer.Address, "approved");
        var a = SendAsync(host, endpoint);
        try {
            await arrived[0].Task.WaitAsync(Wait);
            var b = SendAsync(host, endpoint);
            await arrived[1].Task.WaitAsync(Wait);
            finish[0].TrySetResult();
            var initial = await a.WaitAsync(Wait);
            Assert.Equal(1, initial.Attempt);
            var expectedFirst = first == "invalid" ? clock.GetUtcNow().AddTicks(TimeSpan.TicksPerMinute / 120) : clock.GetUtcNow().AddSeconds(int.Parse(first, System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(TransportStatus.TransientFailure, initial.Result.Status);
            Assert.Equal(expectedFirst, initial.Result.RetryAt);
            finish[1].TrySetResult();
            var observed = await b.WaitAsync(Wait);
            Assert.Equal(1, observed.Attempt);
            Assert.Equal(TransportStatus.TransientFailure, observed.Result.Status);
            var expectedSecond = indefinite ? clock.GetUtcNow().AddSeconds(30) : clock.GetUtcNow().AddMinutes(2);
            Assert.Equal(expectedSecond, observed.Result.RetryAt);
            clock.Advance(indefinite ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromMinutes(1));
            var blocked = await SendAsync(host, endpoint);
            Assert.Equal(TransportStatus.TransientFailure, Assert.IsType<PushNotSent>(blocked.Result).Status);
            Assert.Null(blocked.Attempt);
            Assert.Equal(observed.Result.RetryAt, blocked.Result.RetryAt);
            Assert.Equal(2, posts);
        } finally {
            foreach (var gate in finish) gate.TrySetResult();
        }
    }

    [Theory]
    [InlineData(410, false)]
    [InlineData(410, true)]
    [InlineData(429, true)]
    public async Task Settle_Gone_Or_Rate_Limit_Only_Against_The_Observed_Binding(int status, bool rebind) {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var posts = 0;
        await using var peer = await CloudEventHttpPeer.StartAsync(async context => {
            if (Interlocked.Increment(ref posts) == 1) {
                arrived.TrySetResult();
                await finish.Task.WaitAsync(context.RequestAborted);
                context.Response.StatusCode = status;
                if (status == 429) context.Response.Headers.RetryAfter = "60";
            } else context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        using var http = peer.CreateClient([peer.Address]);
        await using var host = await HostAsync(http);
        var endpoint = await EnrollAsync(host, peer.Address, "approved");
        var pending = SendAsync(host, endpoint);
        try {
            await arrived.Task.WaitAsync(Wait);
            await using var scope = host.Services.CreateAsyncScope();
            var targets = scope.ServiceProvider.GetRequiredService<ISubscriptionTargets>();
            var next = endpoint;
            if (rebind) {
                var row = await targets.FindAsync(endpoint);
                Assert.NotNull(row);
                var rebound = await scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>().RebindAsync(
                    "users/alice", endpoint.Reference, endpoint.Version, row.Timestamp,
                    new(new(peer.Address.OriginalString, new() { ["authorization"] = "Bearer replacement" })), Metadata("approved"));
                next = endpoint with { Version = rebound.BindingVersion };
            }
            finish.TrySetResult();
            var observed = await pending.WaitAsync(Wait);
            Assert.Equal(TransportStatus.Revoked, observed.Result.Status);
            Assert.Null(observed.Result.RetryAt);
            Assert.Equal(1, observed.Attempt);
            Assert.Null(await targets.FindAsync(endpoint));
            if (rebind) Assert.Equal(TransportStatus.Accepted, (await SendAsync(host, next)).Result.Status);
            Assert.Equal(rebind ? 2 : 1, posts);
        } finally {
            finish.TrySetResult();
        }
    }

    [Theory]
    [InlineData(StatusCodes.Status410Gone, false)]
    [InlineData(StatusCodes.Status429TooManyRequests, false)]
    [InlineData(StatusCodes.Status410Gone, true)]
    [InlineData(StatusCodes.Status429TooManyRequests, true)]
    public async Task A_Late_Post_Response_Cannot_Revoke_Or_Pause_New_Consent_On_The_Same_Binding(int status, bool callback) {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renewing = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var grant = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var posts = 0;
        var checks = 0;
        await using var peer = await CloudEventHttpPeer.StartAsync(async context => {
            if (HttpMethods.IsOptions(context.Request.Method)) {
                var renewal = Interlocked.Increment(ref checks) == 2;
                if (renewal) {
                    var ticket = callback ? new Uri(context.Request.Headers["WebHook-Request-Callback"].ToString()).Segments[^1] : null;
                    renewing.TrySetResult(ticket);
                    await grant.Task.WaitAsync(context.RequestAborted);
                }
                if (!renewal || !callback) {
                    context.Response.Headers["WebHook-Allowed-Origin"] = Origin;
                    context.Response.Headers["WebHook-Allowed-Rate"] = "1";
                }
                context.Response.StatusCode = StatusCodes.Status204NoContent;
            } else if (Interlocked.Increment(ref posts) == 1) {
                arrived.TrySetResult();
                await finish.Task.WaitAsync(context.RequestAborted);
                context.Response.StatusCode = status;
                if (status == StatusCodes.Status429TooManyRequests) context.Response.Headers["Retry-After"] = "60";
            } else {
                context.Response.StatusCode = StatusCodes.Status204NoContent;
            }
        });
        using var http = peer.CreateClient([peer.Address], new PushHttpOptions { MaxConcurrentRequests = 2 });
        var clock = new MutableTime();
        await using var host = await HostAsync(http, clock, callback ? new Uri("https://sender.example.test/callback/") : null);
        var endpoint = await EnrollAsync(host, peer.Address, "registration");
        await using var scope = host.Services.CreateAsyncScope();
        var verification = scope.ServiceProvider.GetRequiredService<WebHookConsent>();
        Assert.Equal(WebHookConsentOutcome.Granted, await verification.VerifyAsync(endpoint));
        var renewal = verification.VerifyAsync(endpoint).AsTask();
        try {
            var ticket = await renewing.Task.WaitAsync(Wait);
            var pending = SendAsync(host, endpoint);
            await arrived.Task.WaitAsync(Wait);
            clock.Advance(TimeSpan.FromMinutes(1));
            grant.TrySetResult();
            Assert.Equal(callback ? WebHookConsentOutcome.Pending : WebHookConsentOutcome.Granted, await renewal.WaitAsync(Wait));
            if (callback) {
                Assert.NotNull(ticket);
                Assert.True(await CallbackAsync(host, ticket));
            }
            finish.TrySetResult();

            var stale = await pending.WaitAsync(Wait);
            Assert.Equal(TransportStatus.Revoked, stale.Result.Status);
            Assert.Equal(1, stale.Attempt);
            Assert.Equal(TransportStatus.Accepted, (await SendAsync(host, endpoint)).Result.Status);
            Assert.Equal(2, posts);
        } finally {
            grant.TrySetResult();
            finish.TrySetResult();
        }
    }

    [Theory]
    [InlineData("Sat, 19 Dec 2026 10:05:00 GMT")]
    [InlineData("Saturday, 19-Dec-26 10:05:00 GMT")]
    [InlineData("Sat Dec 19 10:05:00 2026")]
    public async Task Persist_RetryAfter_From_Observed_Headers_When_The_Response_Body_Is_Too_Large(string retryAfter) {
        var posts = 0;
        await using var peer = await CloudEventHttpPeer.StartAsync(async context => {
            Interlocked.Increment(ref posts);
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = retryAfter;
            context.Response.ContentLength = 32;
            await context.Response.Body.WriteAsync(new byte[32], context.RequestAborted);
        });
        var clock = new MutableTime();
        var now = new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);
        clock.Advance(now - clock.GetUtcNow());
        using var http = peer.CreateClient([peer.Address]);
        await using var host = await HostAsync(http, clock);
        var endpoint = await EnrollAsync(host, peer.Address, "approved");

        var response = await SendAsync(host, endpoint);
        Assert.Equal(1, response.Attempt);
        Assert.Equal(TransportStatus.TransientFailure, response.Result.Status);
        Assert.Equal(now.AddMinutes(5), response.Result.RetryAt);
        var blocked = Assert.IsType<PushNotSent>((await SendAsync(host, endpoint)).Result);
        Assert.Equal(response.Result.RetryAt, blocked.RetryAt);
        Assert.Equal(1, posts);
    }

    [Theory]
    [InlineData(200, 0, null, "webhooks.200.empty_body")]
    [InlineData(200, 1, null, "webhooks.200.missing_content_type")]
    [InlineData(200, 32, "text/plain", "webhooks.200.response_too_large")]
    [InlineData(201, 0, null, "webhooks.201")]
    [InlineData(410, 32, "text/plain", "webhooks.410")]
    [InlineData(202, 0, null, "webhooks.202.processing_incomplete")]
    [InlineData(204, 0, null, "webhooks.204")]
    [InlineData(415, 0, null, "webhooks.415")]
    public async Task Classify_Observed_Post_Status_And_Bounded_Body(int code, int bytes, string? mediaType, string reason) {
        await using var peer = await CloudEventHttpPeer.StartAsync(async context => {
            context.Response.StatusCode = code;
            if (mediaType is not null) context.Response.ContentType = mediaType;
            if (bytes > 0) await context.Response.Body.WriteAsync(new byte[bytes], context.RequestAborted);
        });
        using var http = peer.CreateClient([peer.Address]);
        await using var host = await HostAsync(http);
        var endpoint = await EnrollAsync(host, peer.Address, "approved");

        var outcome = await SendAsync(host, endpoint);
        Assert.Equal(code switch { 410 => TransportStatus.Revoked, 415 => TransportStatus.Rejected, _ => TransportStatus.Accepted },
            outcome.Result.Status);
        Assert.Equal(reason, outcome.Result.Reason);
        Assert.Equal(1, outcome.Attempt);
        if (code == 410) {
            await using var scope = host.Services.CreateAsyncScope();
            Assert.Null(await scope.ServiceProvider.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint));
        }
    }

    [Theory]
    [InlineData(410)]
    [InlineData(429)]
    public async Task Settle_Observed_Headers_Using_An_Independent_Token_When_The_Body_Is_Canceled(int status) {
        const int bodySize = 1024 * 1024;
        using var cancellation = new CancellationTokenSource();
        var bodyProgress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var posts = new ConcurrentQueue<(string Method, string Authorization)>();
        await using var peer = await CloudEventHttpPeer.StartAsync(async context => {
            var credential = context.Request.Headers.Authorization.ToString();
            posts.Enqueue((context.Request.Method, credential));
            if (credential == "Bearer sibling") {
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }

            context.Response.StatusCode = status;
            context.Response.Headers.RetryAfter = "00060";
            context.Response.ContentLength = bodySize;
            // Writing beyond the HTTP/2 flow-control window requires the client to start reading.
            await context.Response.Body.WriteAsync(new byte[bodySize / 2], context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            bodyProgress.TrySetResult();
            await release.Task.WaitAsync(context.RequestAborted);
        }, HttpProtocols.Http2);
        using var http = peer.CreateClient([peer.Address], new PushHttpOptions());
        var settlement = new List<(string? Reference, CancellationToken Token)>();
        var update = new Mock<IRepositoryUpdateAdvisor<SchemataPushSubscription>>();
        var remove = new Mock<IRepositoryRemoveAdvisor<SchemataPushSubscription>>();
        update.SetupGet(advisor => advisor.Order).Returns(int.MinValue);
        remove.SetupGet(advisor => advisor.Order).Returns(int.MinValue);
        update.Setup(advisor => advisor.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<IRepository<SchemataPushSubscription>>(),
                It.IsAny<SchemataPushSubscription>(), It.IsAny<MutationOptions>(), It.IsAny<CancellationToken>()))
            .Returns(RecordSettlement);
        remove.Setup(advisor => advisor.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<IRepository<SchemataPushSubscription>>(),
                It.IsAny<SchemataPushSubscription>(), It.IsAny<MutationOptions>(), It.IsAny<CancellationToken>()))
            .Returns(RecordSettlement);
        var clock = new MutableTime();
        await using var host = await HostAsync(http, clock, configure: services => {
            if (status == 429) services.AddSingleton(update.Object);
            else services.AddSingleton(remove.Object);
        });
        var endpoint = await EnrollAsync(host, peer.Address, "approved");
        var other = await host.EnrollAsync(CloudEventsConstants.Provider, "other", peer.Address.OriginalString, Metadata("approved"),
            new() { ["authorization"] = "Bearer sibling" });

        var sending = SendAsync(host, endpoint, ct: cancellation.Token);
        try {
            await bodyProgress.Task.WaitAsync(Wait);
            cancellation.Cancel();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(Wait));
            Assert.Equal(cancellation.Token, error.CancellationToken);
            var evidence = Assert.IsType<PushResponseBodyException>(PushHttpHandler.FindResponseBody(error));
            Assert.Equal(PushResponseBodyFailure.Interrupted, evidence.Failure);
            Assert.Equal((HttpStatusCode)status, evidence.StatusCode);
            using var observed = evidence.CreateHeaderResponse();
            Assert.Equal("00060", Assert.Single(observed.Headers.NonValidated["Retry-After"]));

            var (reference, token) = Assert.Single(settlement);
            Assert.Equal(endpoint.Reference, reference);
            Assert.True(token.CanBeCanceled);
            Assert.NotEqual(cancellation.Token, token);
            Assert.False(token.IsCancellationRequested);

            if (status == 410) {
                await using var scope = host.Services.CreateAsyncScope();
                Assert.Null(await scope.ServiceProvider.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint));
            } else {
                var outcome = await SendAsync(host, endpoint);
                var blocked = Assert.IsType<PushNotSent>(outcome.Result);
                Assert.Equal(TransportStatus.TransientFailure, blocked.Status);
                Assert.Equal("webhooks.rate_limited", blocked.Reason);
                Assert.Equal(clock.GetUtcNow().AddMinutes(1), blocked.RetryAt);
                Assert.Null(outcome.Attempt);
                Assert.Null(outcome.StartedAt);
            }
            Assert.Equal(("POST", "Bearer original"), Assert.Single(posts));

            var sibling = await SendAsync(host, other);
            Assert.Equal(TransportStatus.Accepted, sibling.Result.Status);
            Assert.Equal(1, sibling.Attempt);
            Assert.Equal([("POST", "Bearer original"), ("POST", "Bearer sibling")], posts.ToArray());
        } finally {
            cancellation.Cancel();
            release.TrySetResult();
        }

        Task<AdviseResult> RecordSettlement(AdviceContext _, IRepository<SchemataPushSubscription> __,
            SchemataPushSubscription entity, MutationOptions ___, CancellationToken token) {
            if (cancellation.IsCancellationRequested) settlement.Add((entity.CanonicalName, token));
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Gone, TransportStatus.Revoked)]
    [InlineData(HttpStatusCode.TooManyRequests, TransportStatus.TransientFailure)]
    public async Task Classify_And_Settle_A_Complete_Response_After_Caller_Cancellation(HttpStatusCode status, TransportStatus expected) {
        using var cancellation = new CancellationTokenSource();
        var posts = 0;
        var http = ManagedPushHost.HttpFactory(async (request, ct) => {
            if (await AdmitAsync(request, ct) is { } denied) throw new PushHttpAdmissionException(denied);
            Assert.Equal(HttpMethod.Post, request.Method);
            posts++;
            var response = new HttpResponseMessage(status);
            response.Headers.Add("Retry-After", "60");
            cancellation.Cancel();
            return response;
        });
        var clock = new MutableTime();
        await using var host = await HostAsync(http, clock);
        var metadata = Metadata("approved");
        metadata.Remove("cloudevents.requested_rate");
        var endpoint = await host.EnrollAsync(CloudEventsConstants.Provider, "complete", "https://receiver.example.test/hook",
            metadata, new() { ["authorization"] = "Bearer original" });

        var canceled = await Assert.ThrowsAsync<PushExecutionCanceledException>(() => SendAsync(host, endpoint, ct: cancellation.Token));
        Assert.Equal(cancellation.Token, canceled.CancellationToken);
        var completed = Assert.Single(canceled.PartialReport.Outcomes);
        Assert.Equal(1, completed.Attempt);
        Assert.Equal(expected, completed.Result.Status);
        if (status == HttpStatusCode.Gone) {
            Assert.Equal("webhooks.410", completed.Result.Reason);
            Assert.Null(completed.Result.RetryAt);
            await using var scope = host.Services.CreateAsyncScope();
            Assert.Null(await scope.ServiceProvider.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint));
        } else {
            Assert.Equal("webhooks.429", completed.Result.Reason);
            Assert.Equal(clock.GetUtcNow().AddMinutes(1), completed.Result.RetryAt);
            var refused = await SendAsync(host, endpoint);
            var blocked = Assert.IsType<PushNotSent>(refused.Result);
            Assert.Equal(expected, blocked.Status);
            Assert.Equal(completed.Result.RetryAt, blocked.RetryAt);
            Assert.Null(refused.Attempt);
        }
        Assert.Equal(1, posts);
    }

    [Theory]
    [InlineData(false, PushResponseBodyFailure.TooLarge)]
    [InlineData(false, PushResponseBodyFailure.Interrupted)]
    [InlineData(true, PushResponseBodyFailure.TooLarge)]
    [InlineData(true, PushResponseBodyFailure.Interrupted)]
    public async Task Apply_Observed_Success_Headers_When_The_Body_Is_Unavailable(bool options, PushResponseBodyFailure failure) {
        var methods = new List<HttpMethod>();
        var http = ManagedPushHost.HttpFactory(async (request, ct) => {
            if (await AdmitAsync(request, ct) is { } denied) throw new PushHttpAdmissionException(denied);
            methods.Add(request.Method);
            using var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (request.Method == HttpMethod.Options) {
                response.Headers.Add("WebHook-Allowed-Origin", Origin);
                response.Headers.Add("WebHook-Allowed-Rate", "12");
            }
            if (options == (request.Method == HttpMethod.Options)) throw new PushResponseBodyException(response, failure);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var clock = new MutableTime();
        await using var host = await HostAsync(http, clock);
        var endpoint = await EnrollAsync(host, new Uri("https://receiver.example.test/hook"), options ? "registration" : "approved", rate: "24");
        if (options) {
            await using var scope = host.Services.CreateAsyncScope();
            Assert.Equal(WebHookConsentOutcome.Granted, await scope.ServiceProvider.GetRequiredService<WebHookConsent>().VerifyAsync(endpoint));
        }

        var result = await SendAsync(host, endpoint);
        Assert.Equal(TransportStatus.Accepted, result.Result.Status);
        Assert.Equal(1, result.Attempt);
        if (options) {
            for (var sent = 1; sent < 12; sent++) {
                Assert.Equal(TransportStatus.Accepted, (await SendAsync(host, endpoint)).Result.Status);
            }

            var refused = Assert.IsType<PushNotSent>((await SendAsync(host, endpoint)).Result);
            Assert.Equal("webhooks.rate_limited", refused.Reason);
            Assert.Equal(clock.GetUtcNow().AddMinutes(1), refused.RetryAt);
            Assert.Equal(HttpMethod.Options, methods[0]);
            Assert.Equal(12, methods.Count - 1);
            Assert.All(methods.GetRange(1, 12), method => Assert.Equal(HttpMethod.Post, method));
        } else {
            Assert.Equal(failure == PushResponseBodyFailure.Interrupted ? "webhooks.200.response_unavailable" : "webhooks.200.response_too_large", result.Result.Reason);
            Assert.Equal(HttpMethod.Post, Assert.Single(methods));
        }
    }

    [Theory]
    [InlineData("direct")]
    [InlineData("early-callback")]
    [InlineData("pending-callback")]
    public async Task Cancel_A_Claimed_Challenge_Even_If_Options_Returns_Success(string scenario) {
        using var cancellation = new CancellationTokenSource();
        var address = new Uri("https://receiver.example.test/hook");
        var methods = new List<HttpMethod>();
        string? ticket = null;
        ManagedPushHost host = null!;
        var http = ManagedPushHost.HttpFactory(async (request, ct) => {
            if (await AdmitAsync(request, ct) is { } denied) throw new PushHttpAdmissionException(denied);
            methods.Add(request.Method);
            var response = new HttpResponseMessage(HttpStatusCode.NoContent);
            if (request.Method != HttpMethod.Options) return response;
            Assert.Equal(Origin, Assert.Single(request.Headers.GetValues("WebHook-Request-Origin")));
            ticket = new Uri(Assert.Single(request.Headers.GetValues("WebHook-Request-Callback"))).Segments[^1];
            var first = methods.Count == 1;
            if (first && scenario == "early-callback") Assert.True(await CallbackAsync(host, ticket, new(15)));
            if (!first || scenario == "direct") {
                response.Headers.Add("WebHook-Allowed-Origin", Origin);
                response.Headers.Add("WebHook-Allowed-Rate", "15");
            }
            if (first) cancellation.Cancel();
            return response;
        });
        await using var active = await HostAsync(http, new MutableTime(), callback: new Uri("https://sender.example.test/callback/"));
        host = active;
        var endpoint = await EnrollAsync(host, address, "registration");
        await using var scope = host.Services.CreateAsyncScope();
        var consent = scope.ServiceProvider.GetRequiredService<WebHookConsent>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => consent.VerifyAsync(endpoint, cancellation.Token).AsTask());
        var canceledTicket = Assert.IsType<string>(ticket);
        Assert.False(await CallbackAsync(host, canceledTicket, new(15)));
        Assert.Equal("webhooks.consent_required", Assert.IsType<PushNotSent>((await SendAsync(host, endpoint)).Result).Reason);
        Assert.Equal(HttpMethod.Options, Assert.Single(methods));

        Assert.Equal(WebHookConsentOutcome.Granted, await consent.VerifyAsync(endpoint));
        Assert.NotEqual(canceledTicket, Assert.IsType<string>(ticket));
        Assert.Equal(TransportStatus.Accepted, (await SendAsync(host, endpoint)).Result.Status);
        Assert.Equal([HttpMethod.Options, HttpMethod.Options, HttpMethod.Post], methods);
    }

    [Fact]
    public async Task A_Cancellation_After_The_Grant_Commits_Preserves_Permission() {
        using var cancellation = new CancellationTokenSource();
        var optionsReturned = false;
        var posts = 0;
        var writesAfterOptions = 0;
        var postCommit = new Mock<IResourceMutationCommittedAdvisor<SchemataPushSubscription>>();
        postCommit.Setup(advisor => advisor.Prepare(It.IsAny<SchemataPushSubscription>(), Operations.Update))
            .Returns(() => optionsReturned ? (Func<CancellationToken, Task>)(_ => {
                writesAfterOptions++;
                if (writesAfterOptions == 1) cancellation.Cancel();
                return Task.CompletedTask;
            }) : null);
        var http = ManagedPushHost.HttpFactory(async (request, ct) => {
            if (await AdmitAsync(request, ct) is { } denied) throw new PushHttpAdmissionException(denied);
            var response = new HttpResponseMessage(HttpStatusCode.NoContent);
            if (request.Method == HttpMethod.Options) {
                response.Headers.Add("WebHook-Allowed-Origin", Origin);
                response.Headers.Add("WebHook-Allowed-Rate", "12");
                optionsReturned = true;
            } else {
                Assert.Equal(HttpMethod.Post, request.Method);
                posts++;
            }
            return response;
        });
        var clock = new MutableTime();
        await using var host = await HostAsync(http, clock, configure: services => services.AddSingleton(postCommit.Object));
        var endpoint = await EnrollAsync(host, new Uri("https://receiver.example.test/hook"), "registration", rate: "24");
        await using var scope = host.Services.CreateAsyncScope();

        Assert.Equal(WebHookConsentOutcome.Granted,
            await scope.ServiceProvider.GetRequiredService<WebHookConsent>().VerifyAsync(endpoint, cancellation.Token));
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(1, writesAfterOptions);
        for (var sent = 0; sent < 12; sent++) {
            Assert.Equal(TransportStatus.Accepted, (await SendAsync(host, endpoint)).Result.Status);
        }

        var refused = Assert.IsType<PushNotSent>((await SendAsync(host, endpoint)).Result);
        Assert.Equal("webhooks.rate_limited", refused.Reason);
        Assert.Equal(clock.GetUtcNow().AddMinutes(1), refused.RetryAt);
        Assert.Equal(12, posts);
    }

    private static async ValueTask<PushNotSent?> AdmitAsync(HttpRequestMessage request, CancellationToken ct) {
        if (!request.Options.TryGetValue(PushHttpHandler.BeforeSend, out var admit)) return null;
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
        return await admit(body, static () => { }, ct);
    }

    [Fact]
    public async Task Plain_Http_Sibling_Delivers_Without_A_Web_Hook_Token_Or_Consent() {
        var methods = new ConcurrentQueue<string>();
        await using var peer = await CloudEventHttpPeer.StartAsync(context => {
            methods.Enqueue(context.Request.Method);
            Assert.False(context.Request.Headers.ContainsKey("WebHook-Request-Origin"));
            Assert.False(context.Request.Headers.ContainsKey("Authorization"));
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        using var http = peer.CreateClient([peer.Address]);
        await using var host = await HostAsync(http);
        var plain = await host.EnrollAsync(CloudEventsConstants.Provider, "plain", peer.Address.OriginalString,
            new() { [CloudEventsConstants.RegistrationBinding] = CloudEventsConstants.Bindings.Http });
        var hook = await host.EnrollAsync(CloudEventsConstants.Provider, "hook", peer.Address.OriginalString, Metadata("registration"));
        await using var scope = host.Services.CreateAsyncScope();
        var result = Assert.IsType<PushExecuted>(await scope.ServiceProvider.GetRequiredService<IPushService>().SendAsync(new PushNotification(
            "order", PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, "{}"u8),
            new FixedTarget([new(plain.Reference, plain.Version), new(hook.Reference, hook.Version)], "orders.paid"),
            PushOptions.Default, Source: "/orders")));
        Assert.Equal(2, result.Report.Outcomes.Length);
        var delivered = Assert.Single(result.Report.Outcomes, outcome => outcome.Endpoint == plain);
        Assert.Equal(TransportStatus.Accepted, delivered.Result.Status);
        Assert.Equal(1, delivered.Attempt);
        var missing = Assert.Single(result.Report.Outcomes, outcome => outcome.Endpoint == hook);
        Assert.Equal("webhooks.credentials_missing", Assert.IsType<PushNotSent>(missing.Result).Reason);
        Assert.Null(missing.Attempt);
        Assert.Null(missing.StartedAt);
        var consent = scope.ServiceProvider.GetRequiredService<WebHookConsent>();
        Assert.Equal(WebHookConsentOutcome.Denied, await consent.VerifyAsync(plain));
        Assert.False(await consent.AcceptCallbackAsync("unavailable-challenge", null));
        Assert.Equal(["POST"], methods.ToArray());
    }

    private static Task<ManagedPushHost> HostAsync(HttpMessageHandler http, TimeProvider? clock = null, Uri? callback = null,
                                                    Action<IServiceCollection>? configure = null) =>
        HostAsync(ManagedPushHost.HttpFactory(http), clock, callback, configure);

    private static Task<ManagedPushHost> HostAsync(IHttpClientFactory http, TimeProvider? clock = null, Uri? callback = null,
                                                    Action<IServiceCollection>? configure = null) =>
        ManagedPushHost.StartAsync(schema => schema.UsePush().AddCloudEvents().UseHttpWebHooks(), services => {
            services.AddSingleton(http);
            services.AddSingleton(Moq.Mock.Of<IPushSubscriptionMembershipPolicy>());
            if (clock is not null) services.AddSingleton(clock);
            if (callback is not null) services.Configure<WebHookConsentOptions>(options => options.CallbackBaseUri = callback);
            configure?.Invoke(services);
        }, independentConnections: true);

    private static Task<PushEndpoint> EnrollAsync(ManagedPushHost host, Uri address, string mode, string[]? channels = null, string? rate = null) =>
        host.EnrollAsync(CloudEventsConstants.Provider, "hook", address.OriginalString, Metadata(mode, rate),
            new() { ["authorization"] = "Bearer original" }, channels: channels);

    private static Dictionary<string, string?> Metadata(string mode, string? rate = null) => new() {
        [CloudEventsConstants.RegistrationBinding] = CloudEventsConstants.Bindings.HttpWebHooks,
        ["cloudevents.origin"] = Origin,
        ["cloudevents.consent"] = mode,
        ["cloudevents.requested_rate"] = rate ?? (mode == "approved" ? "120" : "1"),
    };

    private static async Task<bool> CallbackAsync(ManagedPushHost host, string ticket, WebHookAllowedRate? rate = null) {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<WebHookConsent>().AcceptCallbackAsync(ticket, rate);
    }

    private static async Task<DeliveryOutcome> SendAsync(ManagedPushHost host, PushEndpoint endpoint, TimeSpan? ttl = null, string? channel = null,
                                                         CancellationToken ct = default) {
        await using var scope = host.Services.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();
        var report = Assert.IsType<PushExecuted>(await push.SendAsync(new PushNotification(
            "order", PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, "{}"u8),
            channel is null ? new FixedTarget([new(endpoint.Reference, endpoint.Version)], "orders.paid") : new ChannelTarget(channel, "orders.paid"),
            PushOptions.Default with { TimeToLive = ttl }, Source: "/orders"), ct));
        return Assert.Single(report.Report.Outcomes);
    }

    private sealed class ObservedHandler(PushHttpHandler client) : DelegatingHandler(client)
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            var pending = base.SendAsync(request, ct);
            Entered.TrySetResult();
            return pending;
        }
    }

    private sealed class MutableTime : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerDay;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(Interlocked.Read(ref _ticks));
        public void Advance(TimeSpan duration) => Interlocked.Add(ref _ticks, duration.Ticks);
    }
}
