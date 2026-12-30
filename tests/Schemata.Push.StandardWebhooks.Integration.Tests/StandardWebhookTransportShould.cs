using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Push.Foundation;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Models;
using Schemata.Push.StandardWebhooks.Tests;
using Schemata.Push.Tests.Fixtures;
using Xunit;

namespace Schemata.Push.StandardWebhooks.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed partial class StandardWebhookTransportShould
{
    [Fact]
    public async Task Missing_Signing_Material_Rejects_Only_That_Managed_Binding() {
        var otherAddress = new Uri("https://other.example.test/hook");
        var sentRequests = 0;
        var http = ManagedPushHost.HttpFactory((request, _) => {
            Assert.Equal(otherAddress, request.RequestUri);
            Assert.True(request.Headers.Contains("webhook-signature"));
            Interlocked.Increment(ref sentRequests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        await using var app = await OpenAsync(http);
        var missing = await app.EnrollAsync(StandardWebhookConstants.Provider, "missing", WebhookVectors.Address.OriginalString);
        var valid = await EnrollAsync(app, otherAddress);
        await using var scope = app.Services.CreateAsyncScope();

        var sent = Assert.IsType<PushExecuted>(await scope.ServiceProvider.GetRequiredService<IPushService>().SendAsync(new PushNotification(
            "example-event", PushContent.FromBytes(PushConstants.Content.Bytes, PushConstants.MediaTypes.OctetStream, "payload"u8),
            new FixedTarget([new(missing.Reference, missing.Version), new(valid.Reference, valid.Version)]), PushOptions.Default)));

        var rejected = Assert.Single(sent.Report.Outcomes, outcome => outcome.Endpoint == missing);
        Assert.Equal("missing-signing-keys", Assert.IsType<PushNotSent>(rejected.Result).Reason);
        Assert.Null(rejected.Attempt);
        Assert.Equal(TransportStatus.Accepted, Assert.Single(sent.Report.Outcomes, outcome => outcome.Endpoint == valid).Result.Status);
        Assert.Equal(1, sentRequests);
    }

    [Theory]
    [InlineData("expiry", TransportStatus.Expired, "ttl-elapsed")]
    [InlineData("rebind", TransportStatus.Revoked, "endpoint-version-mismatch")]
    [InlineData("pause", TransportStatus.Skipped, "endpoint-verification-paused")]
    [InlineData("retire", TransportStatus.Revoked, "endpoint-version-mismatch")]
    public async Task Recheck_The_Managed_Binding_After_External_Signing_Key_Retrieval(string change, TransportStatus status, string reason) {
        var clock = new FixedWebhookTime(WebhookVectors.When);
        var expiry = clock.GetUtcNow().AddSeconds(1);
        using var key = StandardWebhookHmacKey.FromEncodedSecret("current", WebhookVectors.Secret);
        var keys = new Mock<IStandardWebhookKeys>(MockBehavior.Strict);
        var sentCount = 0;
        var http = ManagedPushHost.HttpFactory((_, _) => {
            Interlocked.Increment(ref sentCount);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        await using var app = await OpenAsync(http, clock, services => services.AddSingleton(keys.Object));
        var endpoint = await EnrollAsync(app, WebhookVectors.Address);
        keys.Setup(source => source.GetAsync(endpoint, It.IsAny<CancellationToken>())).Returns(async () => {
            await using var scope = app.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var row = await services.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint);
            Assert.NotNull(row);
            var manager = services.GetRequiredService<IPushSubscriptionManager>();
            switch (change) {
                case "expiry": clock.Advance(TimeSpan.FromSeconds(1)); break;
                case "rebind": await manager.RebindAsync("users/alice", endpoint.Reference, endpoint.Version, row.Timestamp,
                    new(new("https://new.example.test/hook"))); break;
                case "pause": await manager.UpdateStateAsync("users/alice", endpoint.Reference, endpoint.Version, row.Timestamp,
                    JsonSerializer.Serialize(new PushBindingState(PushBindingPermission.Paused))); break;
                case "retire": await manager.RemoveAsync("users/alice", endpoint.Reference, endpoint.Version, row.Timestamp); break;
            }
            return new StandardWebhookKeySet(Guid.NewGuid(), key, []);
        });
        await using var sender = app.Services.CreateAsyncScope();
        var result = await sender.ServiceProvider.GetRequiredKeyedService<IPushTransport>(endpoint.Provider)
            .TrySendAsync(Attempt(endpoint, expiry));

        Assert.Equal((status, reason), (result.Status, Assert.IsType<PushNotSent>(result).Reason));
        Assert.Equal(0, sentCount);
    }

    [Theory]
    [InlineData("expiry", TransportStatus.Expired, "ttl-elapsed")]
    [InlineData("rebind", TransportStatus.Revoked, "endpoint-version-mismatch")]
    [InlineData("pause", TransportStatus.Skipped, "endpoint-verification-paused")]
    [InlineData("retire", TransportStatus.Revoked, "endpoint-version-mismatch")]
    [InlineData("address", TransportStatus.Revoked, "endpoint-changed")]
    [InlineData("fragment", TransportStatus.Rejected, "invalid-address")]
    [InlineData("lookup", TransportStatus.Rejected, "endpoint-lookup-failed")]
    public async Task Stop_A_Prepared_Post_When_Final_Binding_Admission_Fails(string change, TransportStatus expected, string reason) {
        var clock = new FixedWebhookTime(WebhookVectors.When);
        var expires = change == "expiry" ? clock.GetUtcNow().AddMinutes(1) : (DateTimeOffset?)null;
        var posts = 0;
        await using var peer = await WebhookResponseServer.StartAsync(context => {
            Interlocked.Increment(ref posts);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        using var http = peer.CreateClient();
        using var key = StandardWebhookHmacKey.FromEncodedSecret("current", WebhookVectors.Secret);
        var keys = new Mock<IStandardWebhookKeys>(MockBehavior.Strict);
        var snapshot = new StandardWebhookKeySet(Guid.NewGuid(), key, []);
        await using var host = await OpenAsync(http, clock, services => services.AddSingleton(keys.Object));
        var endpoint = await EnrollAsync(host, peer.Address);
        var reads = 0;
        keys.Setup(value => value.GetAsync(endpoint, It.IsAny<CancellationToken>())).Returns(async () => {
            if (Interlocked.Increment(ref reads) != 2) return snapshot;
            if (change == "lookup") throw new OperationCanceledException("Independent key lookup stopped.");
            if (change == "expiry") {
                clock.Advance(TimeSpan.FromMinutes(1));
                return snapshot;
            }
            await using var mutation = host.Services.CreateAsyncScope();
            var services = mutation.ServiceProvider;
            var database = services.GetRequiredService<ManagedPushHost.Subscriptions>();
            var rows = database.PushSubscriptions.Where(row => row.CanonicalName == endpoint.Reference);
            var row = await rows.SingleAsync();
            var manager = services.GetRequiredService<IPushSubscriptionManager>();
            switch (change) {
                case "rebind":
                    await manager.RebindAsync("users/alice", endpoint.Reference, endpoint.Version, row.Timestamp,
                        new(new(peer.Address.OriginalString, new() { ["whsec"] = WebhookVectors.Secret })));
                    break;
                case "pause":
                    await manager.UpdateStateAsync("users/alice", endpoint.Reference, endpoint.Version, row.Timestamp,
                        JsonSerializer.Serialize(new PushBindingState(PushBindingPermission.Paused)));
                    break;
                case "retire":
                    await manager.RemoveAsync("users/alice", endpoint.Reference, endpoint.Version, row.Timestamp);
                    break;
                default:
                    var address = change == "fragment" ? new Uri(peer.Address, "#changed") : new Uri(peer.Address, "/replacement");
                    var protectedBinding = services.GetRequiredService<PushBindingProtection>()
                        .ProtectBinding(row, new PushBindingMaterial(address.OriginalString));
                    await rows.ExecuteUpdateAsync(setters => setters.SetProperty(value => value.ProtectedBinding, protectedBinding));
                    break;
            }
            return snapshot;
        });
        await using var scope = host.Services.CreateAsyncScope();
        var transport = scope.ServiceProvider.GetRequiredKeyedService<IPushTransport>(endpoint.Provider);

        var result = Assert.IsType<PushNotSent>(await transport.TrySendAsync(Attempt(endpoint, expires)));

        Assert.Equal((expected, reason), (result.Status, result.Reason));
        Assert.Equal(2, reads);
        Assert.Equal(0, Volatile.Read(ref posts));
    }

    [Theory]
    [InlineData("stale", TransportStatus.Revoked, "endpoint-version-mismatch")]
    [InlineData("expired", TransportStatus.Expired, "ttl-elapsed")]
    [InlineData("paused", TransportStatus.Skipped, "endpoint-verification-paused")]
    public async Task Binding_Admission_Denies_Before_Signing_Or_Sending(string change, TransportStatus status, string reason) {
        var keys = new Mock<IStandardWebhookKeys>(MockBehavior.Strict);
        var calls = 0;
        var http = ManagedPushHost.HttpFactory((_, _) => {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        await using var host = await OpenAsync(http, configure: services => services.AddSingleton(keys.Object));
        var endpoint = await EnrollAsync(host, WebhookVectors.Address);
        if (change == "paused") {
            await using var mutation = host.Services.CreateAsyncScope();
            var services = mutation.ServiceProvider;
            var row = Assert.IsType<Schemata.Push.Skeleton.Entities.SchemataPushSubscription>(
                await services.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint));
            await services.GetRequiredService<IPushSubscriptionManager>().UpdateStateAsync("users/alice", endpoint.Reference,
                endpoint.Version, row.Timestamp, JsonSerializer.Serialize(new PushBindingState(PushBindingPermission.Paused)));
        }

        await using var scope = host.Services.CreateAsyncScope();
        var transport = scope.ServiceProvider.GetRequiredKeyedService<IPushTransport>(endpoint.Provider);
        var selected = change == "stale" ? endpoint with { Version = Guid.NewGuid() } : endpoint;
        var attempt = Attempt(selected, change == "expired" ? WebhookVectors.When : null);

        var result = Assert.IsType<PushNotSent>(await transport.TrySendAsync(attempt));
        Assert.Equal((status, reason), (result.Status, result.Reason));
        keys.VerifyNoOtherCalls();
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Missing_Webhook_Keys_Do_Not_Prevent_Another_Provider_From_Delivering() {
        var calls = 0;
        var http = ManagedPushHost.HttpFactory((_, _) => {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        var other = new Mock<IPushTransport>(MockBehavior.Strict);
        await using var host = await OpenAsync(http, configure: services => services.AddKeyedSingleton("other", other.Object));
        await host.EnrollAsync(StandardWebhookConstants.Provider, "no-key", WebhookVectors.Address.OriginalString);
        await using var scope = host.Services.CreateAsyncScope();
        var service = scope.ServiceProvider;
        var subscription = await service.GetRequiredService<IPushSubscriptionManager>().AddAsync("users/alice", "other", "endpoint");
        Assert.NotNull(subscription);
        var endpoint = new PushEndpoint("other", Assert.IsType<string>(subscription.CanonicalName), subscription.BindingVersion);
        other.Setup(value => value.TrySendAsync(It.Is<PushAttempt>(attempt => attempt.Delivery.Endpoint == endpoint),
                  It.IsAny<CancellationToken>()))
             .ReturnsAsync(new TransportResult(TransportStatus.Accepted, Receipt: "other-ok"));

        var result = Assert.IsType<PushExecuted>(await service.GetRequiredService<IPushService>().SendAsync(new PushNotification(
            "msg_other_1", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "hello"u8),
            new FixedTarget([new(endpoint.Reference, endpoint.Version)]), PushOptions.Default)));

        Assert.Equal(PushSummary.AllAccepted, result.Report.Summary);
        Assert.Equal("other-ok", Assert.Single(result.Report.Outcomes).Result.Receipt);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task An_In_Flight_Gone_Cannot_Retire_A_Replacement() {
        var calls = 0;
        ManagedPushHost app = null!;
        PushEndpoint endpoint = default!;
        var replacement = new Uri("https://new.example.test/hook");
        PushEndpoint? rebound = null;
        var http = ManagedPushHost.HttpFactory(async (request, ct) => {
            Interlocked.Increment(ref calls);
            Assert.Equal(WebhookVectors.Address, request.RequestUri);
            await using var mutation = app.Services.CreateAsyncScope();
            var services = mutation.ServiceProvider;
            var row = await services.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint, ct);
            Assert.NotNull(row);
            var view = await services.GetRequiredService<IPushSubscriptionManager>().RebindAsync("users/alice", endpoint.Reference,
                endpoint.Version, row.Timestamp, new(new(replacement.OriginalString, new() { ["whsec"] = WebhookVectors.Secret })), ct: ct);
            rebound = endpoint with { Version = view.BindingVersion };
            return new HttpResponseMessage(HttpStatusCode.Gone);
        });
        app = await OpenAsync(http);
        await using var owned = app;
        endpoint = await EnrollAsync(app, WebhookVectors.Address);
        await using var sender = app.Services.CreateAsyncScope();
        var transport = sender.ServiceProvider.GetRequiredKeyedService<IPushTransport>(endpoint.Provider);
        var result = await transport.TrySendAsync(Attempt(endpoint));

        Assert.Equal((TransportStatus.Revoked, "endpoint-version-mismatch"), (result.Status, result.Reason));
        var fresh = Assert.IsType<PushEndpoint>(rebound);
        Assert.NotEqual(endpoint.Version, fresh.Version);
        Assert.IsType<PushNotSent>(await transport.TrySendAsync(Attempt(endpoint)));
        await using var scope = app.Services.CreateAsyncScope();
        Assert.NotNull(await scope.ServiceProvider.GetRequiredService<ISubscriptionTargets>().FindAsync(fresh));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(HttpStatusCode.Gone)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Propagate_Caller_Cancellation_And_Retire_Only_An_Observed_Gone(HttpStatusCode? status) {
        using var cancellation = new CancellationTokenSource();
        var http = ManagedPushHost.HttpFactory((_, _) => {
            cancellation.Cancel();
            if (status is not { } received) return Task.FromCanceled<HttpResponseMessage>(cancellation.Token);
            using var response = new HttpResponseMessage(received);
            return Task.FromException<HttpResponseMessage>(new OperationCanceledException("Canceled after headers.",
                new PushResponseBodyException(response, PushResponseBodyFailure.Interrupted), cancellation.Token));
        });
        await using var app = await OpenAsync(http);
        var endpoint = await EnrollAsync(app, WebhookVectors.Address);
        await using var sender = app.Services.CreateAsyncScope();
        var transport = sender.ServiceProvider.GetRequiredKeyedService<IPushTransport>(endpoint.Provider);

        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.TrySendAsync(Attempt(endpoint), cancellation.Token).AsTask());
        Assert.Equal(cancellation.Token, canceled.CancellationToken);
        await using var scope = app.Services.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint);
        if (status == HttpStatusCode.Gone) Assert.Null(row);
        else Assert.NotNull(row);
    }

    [Theory]
    [InlineData(true, TransportStatus.Rejected, "destination-denied")]
    [InlineData(false, TransportStatus.Unknown, "transport-failed")]
    public async Task Distinguish_A_Destination_Denial_From_An_Indeterminate_Send(bool denied, TransportStatus expected, string reason) {
        var http = ManagedPushHost.HttpFactory((_, _) => Task.FromException<HttpResponseMessage>(denied
            ? new PushDestinationDeniedException("destination_ip_denied")
            : new TaskCanceledException("Private address https://receiver.example.test/hook?token=secret")));
        await using var app = await OpenAsync(http);
        var endpoint = await EnrollAsync(app, WebhookVectors.Address);
        await using var scope = app.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredKeyedService<IPushTransport>(endpoint.Provider).TrySendAsync(Attempt(endpoint));
        Assert.Equal((expected, reason), (result.Status, result.Reason));
        Assert.Equal(denied, result is PushNotSent);
        Assert.Null(result.Receipt);
    }

    private static Task<ManagedPushHost> OpenAsync(HttpMessageHandler http, TimeProvider? clock = null, Action<IServiceCollection>? configure = null) =>
        OpenAsync(ManagedPushHost.HttpFactory(http), clock, configure);

    private static Task<ManagedPushHost> OpenAsync(IHttpClientFactory http, TimeProvider? clock = null, Action<IServiceCollection>? configure = null) =>
        ManagedPushHost.StartAsync(schema => schema.UsePush().AddStandardWebhooks().UseSymmetricSigning(), services => {
            services.AddSingleton<TimeProvider>(clock ?? new FixedWebhookTime(WebhookVectors.When));
            services.AddSingleton(http);
            configure?.Invoke(services);
        });

    private static Task<PushEndpoint> EnrollAsync(ManagedPushHost app, Uri address) =>
        app.EnrollAsync(StandardWebhookConstants.Provider, WebhookVectors.EndpointId, address.OriginalString,
            credentials: new() { ["whsec"] = WebhookVectors.Secret });

    private static PushAttempt Attempt(PushEndpoint endpoint, DateTimeOffset? expires = null) => new(new PushDelivery(
        "delivery-1", "msg_event_1", endpoint, PushContent.FromBytes(PushConstants.Content.Bytes, PushConstants.MediaTypes.OctetStream, [0, 255]),
        expires, PushOptions.Default), 1, WebhookVectors.When);
}
