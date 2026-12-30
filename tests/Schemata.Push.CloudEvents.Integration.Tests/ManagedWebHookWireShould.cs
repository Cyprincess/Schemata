using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Push.CloudEvents.Http.WebHooks;
using Schemata.Push.CloudEvents.Tests;
using Schemata.Push.Foundation;
using Schemata.Push.Skeleton;
using Schemata.Push.Tests.Fixtures;
using Xunit;

namespace Schemata.Push.CloudEvents.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ManagedWebHookWireShould
{
    [Theory]
    [InlineData("?access_token=old", false)]
    [InlineData("?access_token=old", true)]
    [InlineData("?x=1&%61ccess_token=old", false)]
    public async Task Refuse_An_Embedded_Token_At_Enrollment(string query, bool queryAuthorization) {
        var calls = 0;
        var http = ManagedPushHost.HttpFactory((_, _) => {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
        });
        await using var host = await ManagedPushHost.StartAsync(schema => schema.UsePush().AddCloudEvents().UseHttpWebHooks(),
            services => services.AddSingleton(http));
        await Assert.ThrowsAsync<Schemata.Abstractions.Exceptions.InvalidArgumentException>(() =>
            host.EnrollAsync(CloudEventsConstants.Provider, "existing-token", "https://receiver.example.test/hook" + query, Metadata(),
                queryAuthorization ? new() { ["access_token"] = "example" } : new() { ["authorization"] = "Bearer example" }));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("https://receiver.example.test/hook#fragment")]
    [InlineData("https://user@receiver.example.test/hook")]
    public async Task Invalid_Rebinding_Address_Leaves_The_Original_Consent_And_Destination_Usable(string replacement) {
        await using var peer = await CloudEventHttpPeer.StartAsync(context => {
            Assert.Equal("POST", context.Request.Method);
            Assert.Equal("Bearer original", context.Request.Headers.Authorization.ToString());
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        using var http = peer.CreateClient([peer.Address]);
        await using var host = await ManagedPushHost.StartAsync(schema => schema.UsePush().AddCloudEvents().UseHttpWebHooks(),
            services => services.AddSingleton(ManagedPushHost.HttpFactory(http)));
        var metadata = Metadata();
        metadata["cloudevents.consent"] = "approved";
        var endpoint = await host.EnrollAsync(CloudEventsConstants.Provider, "receiver", peer.Address.OriginalString, metadata,
            new() { ["authorization"] = "Bearer original" });
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var original = await services.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint);
        Assert.NotNull(original);

        await Assert.ThrowsAsync<Schemata.Abstractions.Exceptions.InvalidArgumentException>(() =>
            services.GetRequiredService<IPushSubscriptionManager>().RebindAsync("users/alice", endpoint.Reference, endpoint.Version,
                original.Timestamp, new(new(replacement, new() { ["authorization"] = "Bearer replacement" })), metadata).AsTask());

        var outcome = await SendAsync(host, endpoint);
        Assert.Equal(TransportStatus.Accepted, outcome.Result.Status);
        Assert.Equal(1, outcome.Attempt);
    }

    [Theory]
    [InlineData("", "a+b&c= d", "?access_token=a%2Bb%26c%3D%20d")]
    [InlineData("?", "a+b&c= d", "?access_token=a%2Bb%26c%3D%20d")]
    [InlineData("?x=%26", "a+b&c= d", "?x=%26&access_token=a%2Bb%26c%3D%20d")]
    [InlineData("?x=%26&", "a+b&c= d", "?x=%26&access_token=a%2Bb%26c%3D%20d")]
    [InlineData("?x=1", "tok/1+2", "?x=1&access_token=tok%2F1%2B2")]
    [InlineData("?x=1", null, "?x=1")]
    public async Task Preserve_The_Original_Uri_And_Use_Exactly_One_Post_Credential(string suffix, string? queryToken, string expected) {
        const string address = "https://receiver.example.test/notify";
        var requests = new List<(HttpMethod Method, string Address, string Origin, string? Authorization, bool NoStore)>();
        var policy = new PushDestinationPolicy().AllowDestination(new Uri(address + suffix), allowAppendedAccessToken: true);
        var http = ManagedPushHost.HttpFactory(async (request, ct) => {
            byte[] body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            if (request.Options.TryGetValue(PushHttpHandler.BeforeSend, out var admit)
             && await admit(body, () => policy.ValidateRequest(request), ct) is { } denied) throw new PushHttpAdmissionException(denied);
            policy.ValidateRequest(request);
            requests.Add((request.Method, request.RequestUri!.OriginalString,
                Assert.Single(request.Headers.GetValues("WebHook-Request-Origin")),
                request.Headers.TryGetValues("Authorization", out var authorization) ? Assert.Single(authorization) : null,
                request.Headers.CacheControl?.NoStore == true));
            var reply = new HttpResponseMessage(HttpStatusCode.Accepted);
            if (request.Method == HttpMethod.Options) {
                reply.Headers.Add("WebHook-Allowed-Origin", "sender.example.test");
                reply.Headers.Add("WebHook-Allowed-Rate", "*");
            }
            return reply;
        });
        await using var host = await ManagedPushHost.StartAsync(schema => schema.UsePush().AddCloudEvents().UseHttpWebHooks(),
            services => services.AddSingleton(http));
        var metadata = Metadata();
        if (queryToken is null) metadata["cloudevents.consent"] = "approved";
        var endpoint = await host.EnrollAsync(CloudEventsConstants.Provider, "receiver", address + suffix, metadata,
            queryToken is null ? new() { ["authorization"] = "Bearer sample" } : new() { ["access_token"] = queryToken });

        await using var scope = host.Services.CreateAsyncScope();
        var result = Assert.IsType<PushExecuted>(await scope.ServiceProvider.GetRequiredService<IPushService>().SendAsync(new PushNotification(
            "paid-1", PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, "{}"u8),
            new FixedTarget([new(endpoint.Reference, endpoint.Version)], "orders.paid"), PushOptions.Default, Source: "/orders")));

        Assert.Equal(TransportStatus.Accepted, Assert.Single(result.Report.Outcomes).Result.Status);
        if (queryToken is null) {
            Assert.Equal((HttpMethod.Post, address + expected, "sender.example.test", "Bearer sample", false), Assert.Single(requests));
        } else {
            Assert.Equal(new (HttpMethod, string, string, string?, bool)[] {
                (HttpMethod.Options, address + suffix, "sender.example.test", null, false),
                (HttpMethod.Post, address + expected, "sender.example.test", null, true),
            }, requests);
        }
    }

    [Theory]
    [InlineData("selected", null)]
    [InlineData("absent", "webhooks.credentials_missing")]
    [InlineData("lookup-error", "webhooks.credentials_lookup_failed")]
    [InlineData("factory-error", "webhooks.credentials_lookup_failed")]
    [InlineData("missing-body", null)]
    public async Task Use_Only_The_Selected_External_Credential_And_Allow_Empty_Binary_Event(string scenario, string? reason) {
        var posts = new List<(string Method, string Query, string? Authorization, string? Origin, string Type)>();
        await using var peer = await CloudEventHttpPeer.StartAsync(context => {
            posts.Add((context.Request.Method, context.Request.QueryString.Value ?? "",
                Assert.Single(context.Request.Headers.Authorization), Assert.Single(context.Request.Headers["WebHook-Request-Origin"]),
                context.Request.Headers["ce-type"].ToString()));
            context.Response.StatusCode = StatusCodes.Status202Accepted;
            return Task.CompletedTask;
        });
        var address = new Uri(peer.Address, "?x=1");
        using var http = peer.CreateClient([address]);
        var source = new Mock<IWebHookCredentials>(MockBehavior.Strict);
        source.Setup(value => value.GetAsync(It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>()))
            .Returns(() => scenario switch {
                "absent" => ValueTask.FromResult<WebHookToken?>(null),
                "lookup-error" => ValueTask.FromException<WebHookToken?>(new InvalidOperationException("private lookup error")),
                _ => ValueTask.FromResult<WebHookToken?>(new WebHookToken.Header("Bearer", "selected-external")),
            });
        await using var host = await ManagedPushHost.StartAsync(schema => schema.UsePush().AddCloudEvents().UseHttpWebHooks(), services => {
            services.AddSingleton(ManagedPushHost.HttpFactory(http));
            services.AddScoped<IWebHookCredentials>(_ => scenario == "factory-error"
                ? throw new InvalidOperationException("private factory error") : source.Object);
            if (scenario == "missing-body") services.AddSingleton<CloudEventProjection, MissingBodyProjection>();
        });
        var metadata = Metadata();
        metadata["cloudevents.mode"] = "binary";
        metadata["cloudevents.consent"] = "approved";
        var endpoint = await host.EnrollAsync(CloudEventsConstants.Provider, "receiver", address.OriginalString, metadata,
            new() { ["authorization"] = "Bearer registered-fallback" });

        var outcome = await SendAsync(host, endpoint);

        if (reason is null) {
            Assert.Equal(TransportStatus.Accepted, outcome.Result.Status);
            Assert.Equal(("POST", "?x=1", "Bearer selected-external", "sender.example.test", "orders.paid"), Assert.Single(posts));
        } else {
            AssertNotSent(outcome, reason);
            Assert.Empty(posts);
        }
    }

    [Theory]
    [InlineData("rotated", "cloudevents.binding_rotated")]
    [InlineData(null, "webhooks.credentials_missing")]
    public async Task Reject_A_Changed_External_Credential_After_Signing_Without_Consuming_Quota(string? replacement, string reason) {
        var posts = new List<string>();
        await using var peer = await CloudEventHttpPeer.StartAsync(context => {
            posts.Add(context.Request.Headers.Authorization.ToString());
            context.Response.StatusCode = StatusCodes.Status202Accepted;
            return Task.CompletedTask;
        });
        using var http = peer.CreateClient([peer.Address]);
        string? credential = "original";
        var source = new Mock<IWebHookCredentials>(MockBehavior.Strict);
        source.Setup(value => value.GetAsync(It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Volatile.Read(ref credential) is { } current ? new WebHookToken.Header("Bearer", current) : null);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signer = new Mock<IPushHttpSigner>(MockBehavior.Strict);
        signer.Setup(value => value.SignAsync(peer.Address, It.IsAny<ReadOnlyMemory<byte>>(),
                It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Returns(async (Uri _, ReadOnlyMemory<byte> _, DateTimeOffset _, CancellationToken ct) => {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return new Dictionary<string, string> { ["signature"] = "application-proof" };
            });
        await using var host = await ManagedPushHost.StartAsync(schema => schema.UsePush().AddCloudEvents().UseHttpWebHooks(), services => {
            services.AddSingleton(ManagedPushHost.HttpFactory(http));
            services.AddSingleton(source.Object);
            services.AddKeyedSingleton<IPushHttpSigner>(CloudEventsConstants.Provider, signer.Object);
        });
        var metadata = Metadata();
        metadata["cloudevents.consent"] = "approved";
        metadata["cloudevents.requested_rate"] = "1";
        var endpoint = await host.EnrollAsync(CloudEventsConstants.Provider, "receiver", peer.Address.OriginalString, metadata);
        var pending = SendAsync(host, endpoint);
        try {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Volatile.Write(ref credential, replacement);
        } finally {
            release.TrySetResult();
        }

        AssertNotSent(await pending, reason);
        Assert.Empty(posts);
        Volatile.Write(ref credential, "recovered");
        Assert.Equal(TransportStatus.Accepted, (await SendAsync(host, endpoint)).Result.Status);
        Assert.Equal("Bearer recovered", Assert.Single(posts));
    }

    private static async Task<DeliveryOutcome> SendAsync(ManagedPushHost host, PushEndpoint endpoint) {
        await using var scope = host.Services.CreateAsyncScope();
        var result = Assert.IsType<PushExecuted>(await scope.ServiceProvider.GetRequiredService<IPushService>().SendAsync(new PushNotification(
            "paid-1", PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, "{}"u8),
            new FixedTarget([new(endpoint.Reference, endpoint.Version)], "orders.paid"), PushOptions.Default, Source: "/orders")));
        return Assert.Single(result.Report.Outcomes);
    }

    private static void AssertNotSent(DeliveryOutcome outcome, string reason) {
        var refusal = Assert.IsType<PushNotSent>(outcome.Result);
        Assert.Equal(TransportStatus.Rejected, refusal.Status);
        Assert.Equal(reason, refusal.Reason);
        Assert.Null(outcome.Attempt);
        Assert.Null(outcome.StartedAt);
    }

    private sealed class MissingBodyProjection : CloudEventProjection
    {
        public override CloudEvent Project(PushDelivery delivery) => base.Project(delivery) with { Data = new CloudData.Missing() };
    }

    private static Dictionary<string, string?> Metadata() => new() {
        ["cloudevents.binding"] = "http-webhooks",
        ["cloudevents.origin"] = "sender.example.test",
        ["cloudevents.consent"] = "first-send",
    };
}
