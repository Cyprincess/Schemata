using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Push.Foundation;
using Schemata.Push.Foundation.Builders;
using Schemata.Push.Foundation.Jobs;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Tests.Fixtures;
using Schemata.Push.Skeleton.Models;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Push.WebPush.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class WebPushTransportShould
{
    private const string Subject = "mailto:ops@example.com";

    private static readonly IDataProtectionProvider BindingProtection = new EphemeralDataProtectionProvider();

    [Fact]
    public async Task Revoking_Host_Permission_After_Registration_Prevents_Connecting() {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        using var vapid = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var subscriber = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var vapidKey = vapid.ExportParameters(true);
        var address = new Uri("https://push.example.test/sub/registration");
        var keys = new WebPushCredentials(Base64UrlEncoder.Encode(UncompressedPoint(subscriber.ExportParameters(false).Q)),
            Base64UrlEncoder.Encode(new byte[16]));
        var material = new PushBindingMaterial(address.AbsoluteUri, new() { ["p256dh"] = keys.PublicKey, ["auth"] = keys.AuthSecret });

        var connects = 0;
        var resolutions = 0;
        var policy = new PushDestinationPolicy().AllowDestination(address);
        policy.AddressResolver = (_, _) => {
            resolutions++;
            return ValueTask.FromResult(new[] { IPAddress.Parse("203.0.113.20") });
        };
        policy.Connector = (_, _, _) => {
            connects++;
            throw new IOException("Unexpected socket.");
        };

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSchemataPush();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton(policy);
        services.AddDbContextFactory<BrowserDatabase>(options => options.UseSqlite(connection)
            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataPushSubscription, EfCoreRepository<BrowserDatabase, SchemataPushSubscription>>();
        services.AddScoped<IUnitOfWork<BrowserDatabase>, EfCoreUnitOfWork<BrowserDatabase>>();
        services.AddScoped<IRepositoryAddAdvisor<SchemataPushSubscription>, BrowserSubscriptionName>();
        var registry = new ResourceRegistry();
        registry.Add(new ResourceAttribute<SchemataPushSubscription>(), []);
        services.AddSingleton(registry);
        services.AddSingleton<IResourceTypeResolver, DefaultResourceTypeResolver>();
        new SchemataPushBuilder(new SchemataOptions(), services).AddWebPush(VapidOptions(UncompressedPoint(vapidKey.Q), vapidKey.D!));

        await using var root = services.BuildServiceProvider();
        await using (var database = await root.GetRequiredService<IDbContextFactory<BrowserDatabase>>().CreateDbContextAsync()) {
            await database.Database.EnsureCreatedAsync();
        }

        PushEndpoint endpoint;
        await using (var enroll = root.CreateAsyncScope()) {
            var manager = enroll.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
            await Assert.ThrowsAsync<InvalidArgumentException>(() => manager.AddAsync("users/one", WebPushConstants.Provider,
                "browser-invalid", registration: new(material with { Address = "/sub/relative" })).AsTask());
            Assert.False(await manager.ExistsAsync("users/one", WebPushConstants.Provider, "browser-invalid"));
            var row = Assert.IsAssignableFrom<SchemataPushSubscription>(await manager.AddAsync("users/one", WebPushConstants.Provider,
                "browser-one", registration: new(material)));
            endpoint = new(WebPushConstants.Provider, Assert.IsType<string>(row.CanonicalName), row.BindingVersion);
        }

        Assert.True(policy.RemoveDestination(address));

        await using var scope = root.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();
        var executed = Assert.IsType<PushExecuted>(await push.SendAsync(new PushNotification(
            "n-host-revoked", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "blocked"u8), new FixedTarget([new(endpoint.Reference, endpoint.Version)]), PushOptions.Default)));
        var result = Assert.IsType<PushNotSent>(Assert.Single(executed.Report.Outcomes).Result);
        Assert.Equal(TransportStatus.Rejected, result.Status);
        Assert.Equal("destination_denied", result.Reason);
        Assert.Equal(0, resolutions);
        Assert.Equal(0, connects);
    }

    [Fact]
    public async Task Sends_To_The_Repository_Owner_After_Enrollment_In_An_Independent_Scope() {
        await using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();
        await using var server = await IsolatedHttpsPushService.StartAsync();
        using var vapid = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var subscriber = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var vapidKey = vapid.ExportParameters(true);
        var subscriberKey = subscriber.ExportParameters(true);
        var publicKey = UncompressedPoint(subscriberKey.Q);
        var authSecret = RandomNumberGenerator.GetBytes(16);
        var binding = new PushBindingMaterial(server.Endpoint.AbsoluteUri, new() {
            ["p256dh"] = Base64UrlEncoder.Encode(publicKey),
            ["auth"] = Base64UrlEncoder.Encode(authSecret),
        });
        var policy = new PushDestinationPolicy()
            .AllowInternalDestination("127.0.0.1", server.Port, IPAddress.Loopback)
            .AllowDestination(server.Endpoint);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton(policy);
        services.AddScoped(typeof(IOwnerResolver<>), typeof(BrowserOwner<>));
        services.AddSingleton(Mock.Of<IPushSubscriptionMembershipPolicy>());
        services.Configure<PushHttpOptions>(o => o.RemoteCertificateValidationCallback = (_, cert, _, _) => server.MatchesCert(cert));
        services.AddDbContextFactory<BrowserDatabase>(options => options.UseSqlite(database)
            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataPushSubscription, EfCoreRepository<BrowserDatabase, SchemataPushSubscription>>().UseOwner();
        services.AddScoped<IUnitOfWork<BrowserDatabase>, EfCoreUnitOfWork<BrowserDatabase>>();
        services.AddScoped<IRepositoryAddAdvisor<SchemataPushSubscription>, BrowserSubscriptionName>();
        var registry = new ResourceRegistry();
        registry.Add(new ResourceAttribute<SchemataPushSubscription>(), []);
        services.AddSingleton(registry);
        services.AddSingleton<IResourceTypeResolver, DefaultResourceTypeResolver>();
        services.AddSchemataPush();
        new SchemataPushBuilder(new SchemataOptions(), services).AddWebPush(VapidOptions(UncompressedPoint(vapidKey.Q), vapidKey.D!));

        await using var root = services.BuildServiceProvider();
        await using (var schema = await root.GetRequiredService<IDbContextFactory<BrowserDatabase>>().CreateDbContextAsync()) {
            await schema.Database.EnsureCreatedAsync();
        }

        PushEndpoint denied;
        SchemataPushSubscription enrolled;
        await using (var enrollment = root.CreateAsyncScope()) {
            var manager = enrollment.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
            enrolled = Assert.IsAssignableFrom<SchemataPushSubscription>(
                await manager.AddAsync("users/one", WebPushConstants.Provider, "browser-one", registration: new(binding)));
            var delegated = Assert.IsAssignableFrom<SchemataPushSubscription>(await manager.AddAsync(
                "users/two", WebPushConstants.Provider, "browser-two", registration: new(binding)));
            denied = new(WebPushConstants.Provider, Assert.IsType<string>(delegated.CanonicalName), delegated.BindingVersion);
        }

        await using var send = root.CreateAsyncScope();
        var push = send.ServiceProvider.GetRequiredService<IPushService>();
        var notification = new PushNotification("owner", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "owner message"u8),
            new RecipientTarget("users/one"), PushOptions.Default);
        var received = Assert.IsType<PushExecuted>(await push.SendAsync(notification));
        var delivered = Assert.Single(received.Report.Outcomes);
        Assert.Equal("pushSubscriptions/browser-one", delivered.Endpoint.Reference);
        Assert.Equal(TransportStatus.Accepted, delivered.Result.Status);
        Assert.Equal("owner message", Encoding.UTF8.GetString(
            Decrypt((await server.NextRequestAsync()).Body, subscriberKey.D!, publicKey, authSecret)));

        await using (var settings = root.CreateAsyncScope()) {
            var manager = settings.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
            var owner = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "users/one")], "Test"));
            var joined = await manager.JoinChannelAsync(owner, delivered.Endpoint.Reference,
                enrolled.BindingVersion, enrolled.Timestamp, "ops");
            await manager.LeaveChannelAsync(owner, delivered.Endpoint.Reference, joined.BindingVersion, joined.Timestamp, "ops");
        }

        await using var fixedScope = root.CreateAsyncScope();
        var fixedPush = fixedScope.ServiceProvider.GetRequiredService<IPushService>();
        var fixedSend = Assert.IsType<PushExecuted>(await fixedPush.SendAsync(notification with {
            Id = "fixed-after-membership", Target = new FixedTarget([new(delivered.Endpoint.Reference, delivered.Endpoint.Version)]),
        }));
        Assert.Equal(TransportStatus.Accepted, Assert.Single(fixedSend.Report.Outcomes).Result.Status);
        Assert.Equal("owner message", Encoding.UTF8.GetString(
            Decrypt((await server.NextRequestAsync()).Body, subscriberKey.D!, publicKey, authSecret)));

        var refused = Assert.IsType<PushExecuted>(await push.SendAsync(notification with {
            Target = new FixedTarget([new(denied.Reference, denied.Version)]),
        }));
        Assert.Equal(PushSummary.Unmatched, refused.Report.Summary);
        Assert.Empty(refused.Report.Outcomes);
        Assert.Equal(2, server.Count);
    }

    [Theory]
    [InlineData(false, TransportStatus.Accepted)]
    [InlineData(false, TransportStatus.Revoked)]
    [InlineData(true, TransportStatus.Accepted)]
    [InlineData(true, TransportStatus.Revoked)]
    [InlineData(true, TransportStatus.Rejected)]
    public async Task Uses_Rotated_Keys_Only_For_A_Stable_Exact_Binding(bool external, TransportStatus expected) {
        using var vapid = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var first = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var rotated = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        await using var server = await IsolatedHttpsPushService.StartAsync();
        var vapidKey = vapid.ExportParameters(true);
        var rotatedKey = rotated.ExportParameters(true);
        var publicKey = UncompressedPoint(rotatedKey.Q);
        var authSecret = RandomNumberGenerator.GetBytes(16);
        var endpoint = new PushEndpoint(WebPushConstants.Provider, "pushSubscriptions/browser", Guid.NewGuid());
        var oldKeys = new WebPushCredentials(Base64UrlEncoder.Encode(UncompressedPoint(first.ExportParameters(false).Q)),
            Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(16)));
        var newKeys = new WebPushCredentials(Base64UrlEncoder.Encode(publicKey), Base64UrlEncoder.Encode(authSecret));
        var before = Subscription(endpoint, server.Endpoint, Material(oldKeys));
        var after = Subscription(endpoint, server.Endpoint, Material(newKeys));
        after.Uid = before.Uid;
        SchemataPushSubscription? current = before;
        var subscriptions = new Mock<ISubscriptionTargets>(MockBehavior.Strict);
        var reads = 0;
        subscriptions.Setup(x => x.FindAsync(endpoint, It.IsAny<CancellationToken>()))
                     .ReturnsAsync(() => {
                         if (!external && ++reads == 2) return expected == TransportStatus.Revoked ? null : after;
                         return current;
                     });

        IWebPushCredentials? source = null;
        if (external) {
            var credentials = new Mock<IWebPushCredentials>(MockBehavior.Strict);
            credentials.SetupSequence(c => c.GetAsync(endpoint, It.IsAny<CancellationToken>()))
                       .Returns(() => {
                           current = after;
                           return ValueTask.FromResult(oldKeys);
                       })
                       .Returns(() => {
                           current = expected switch {
                               TransportStatus.Revoked => null,
                               TransportStatus.Rejected => Subscription(endpoint, server.Endpoint, Material(newKeys)),
                               _ => after,
                           };
                           return ValueTask.FromResult(newKeys);
                       })
                       .ReturnsAsync(newKeys);
            source = credentials.Object;
        }

        PushBindingMaterial Material(WebPushCredentials keys) =>
            new(server.Endpoint.AbsoluteUri, external ? null : new() { ["p256dh"] = keys.PublicKey, ["auth"] = keys.AuthSecret });
        var policy = new PushDestinationPolicy()
            .AllowInternalDestination("127.0.0.1", server.Port, IPAddress.Loopback)
            .AllowDestination(server.Endpoint);
        await using var provider = BuildServices(VapidOptions(UncompressedPoint(vapidKey.Q), vapidKey.D!),
            subscriptions.Object, source, services => {
                services.AddSingleton(policy);
                services.Configure<PushHttpOptions>(o => o.RemoteCertificateValidationCallback = (_, cert, _, _) => server.MatchesCert(cert));
            });
        await using var scope = provider.CreateAsyncScope();
        var transport = scope.ServiceProvider.GetRequiredKeyedService<IPushTransport>(WebPushConstants.Provider);
        var now = DateTimeOffset.UtcNow;
        var delivery = new PushDelivery("rotation", "notification", endpoint, PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "latest"u8),
            now.AddMinutes(2), PushOptions.Default);

        var result = await transport.TrySendAsync(new PushAttempt(delivery, 1, now));

        Assert.Equal(expected, result.Status);
        if (expected == TransportStatus.Accepted) {
            Assert.Equal("latest", Encoding.UTF8.GetString(
                Decrypt((await server.NextRequestAsync()).Body, rotatedKey.D!, publicKey, authSecret)));
        } else {
            var notSent = Assert.IsType<PushNotSent>(result);
            Assert.Equal(expected == TransportStatus.Revoked ? "binding_changed" : "binding_rotated", notSent.Reason);
            Assert.Equal(0, server.Count);
        }
    }

    [Fact]
    public async Task Encrypt_With_External_Credentials_Rotated_While_Waiting_For_The_Http_Slot() {
        using var vapid = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var previous = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var rotated = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var vapidKey = vapid.ExportParameters(true);
        var recipient = rotated.ExportParameters(true);
        var publicKey = UncompressedPoint(recipient.Q);
        byte[] auth = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
        var oldKeys = new WebPushCredentials(Base64UrlEncoder.Encode(UncompressedPoint(previous.ExportParameters(false).Q)),
            Base64UrlEncoder.Encode(new byte[16]));
        var newKeys = new WebPushCredentials(Base64UrlEncoder.Encode(publicKey), Base64UrlEncoder.Encode(auth));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await IsolatedHttpsPushService.StartAsync(hold: release.Task);
        var holdUri = new Uri($"{server.Origin}/hold");
        var keys = oldKeys;
        var lookup = new Mock<IWebPushCredentials>();
        lookup.Setup(source => source.GetAsync(It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => {
            var snapshot = Volatile.Read(ref keys);
            preparing.TrySetResult();
            return snapshot;
        });
        var options = VapidOptions(UncompressedPoint(vapidKey.Q), vapidKey.D!);
        var signer = new Mock<IPushHttpSigner>(MockBehavior.Strict);
        signer.Setup(value => value.SignAsync(server.Endpoint, It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Uri _, ReadOnlyMemory<byte> body, DateTimeOffset _, CancellationToken _) =>
                new Dictionary<string, string> { ["X-Body-Signature"] = Convert.ToHexString(SHA256.HashData(body.Span)) });
        await using var host = await ManagedPushHost.StartAsync(schema => schema.UsePush().AddWebPush(options), services => {
            services.AddSingleton(lookup.Object);
            services.AddKeyedSingleton(WebPushConstants.Provider, signer.Object);
            services.AddSingleton(new PushDestinationPolicy()
                .AllowInternalDestination("127.0.0.1", server.Port, IPAddress.Loopback)
                .AllowDestination(holdUri).AllowDestination(server.Endpoint));
            services.Configure<PushHttpOptions>(http => {
                http.MaxConcurrentRequests = 1;
                http.ConcurrencyAcquireTimeout = TimeSpan.FromSeconds(10);
                http.RemoteCertificateValidationCallback = (_, cert, _, _) => server.MatchesCert(cert);
            });
        });
        var endpoint = await host.EnrollAsync(WebPushConstants.Provider, "rotating-browser", server.Endpoint.AbsoluteUri);
        await using var scope = host.Services.CreateAsyncScope();
        using var client = scope.ServiceProvider.GetRequiredService<IHttpClientFactory>().CreateClient(PushConstants.HttpClientName);
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();
        using var blocker = new HttpRequestMessage(HttpMethod.Post, holdUri);
        var held = client.SendAsync(blocker);
        try {
            await server.NextRequestAsync();
            var send = push.SendAsync(new PushNotification("external-rotation", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "current keys"u8),
                new FixedTarget([new(endpoint.Reference, endpoint.Version)]), PushOptions.Default)).AsTask();
            await preparing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(send.IsCompleted);
            Volatile.Write(ref keys, newKeys);
            release.TrySetResult();

            var outcome = Assert.Single(Assert.IsType<PushExecuted>(await send).Report.Outcomes);
            Assert.Equal(TransportStatus.Accepted, outcome.Result.Status);
            Assert.Equal(1, outcome.Attempt);
            var request = await server.NextRequestAsync();
            Assert.Equal("current keys", Encoding.UTF8.GetString(Decrypt(request.Body, recipient.D!, publicKey, auth)));
            Assert.Equal(Convert.ToHexString(SHA256.HashData(request.Body)), request.Headers["X-Body-Signature"]);
        } finally {
            release.TrySetResult();
            using var response = await held;
        }
    }

    [Fact]
    public async Task Repeated_And_Rotated_Vapid_Keys_Sign_Encrypted_Messages_Across_Scopes() {
        using var vapid        = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var vapidParameters    = vapid.ExportParameters(true);
        var vapidPublic        = UncompressedPoint(vapidParameters.Q);

        using var subscriber   = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var subscriberParams   = subscriber.ExportParameters(true);
        var subscriberPublic   = UncompressedPoint(subscriberParams.Q);
        var authSecret         = RandomNumberGenerator.GetBytes(16);

        await using var server = await IsolatedHttpsPushService.StartAsync();
        var version            = Guid.NewGuid();
        var endpoint           = new PushEndpoint(WebPushConstants.Provider, "pushSubscriptions/s1", version);
        var row                = Subscription(endpoint, server.Endpoint);
        var creds              = new WebPushCredentials(Base64UrlEncoder.Encode(subscriberPublic), Base64UrlEncoder.Encode(authSecret));

        var policy = new PushDestinationPolicy()
            .AllowInternalDestination("127.0.0.1", server.Port, IPAddress.Loopback)
            .AllowDestination(server.Endpoint);

        await using var provider = BuildServices(
            VapidOptions(vapidPublic, vapidParameters.D!),
            SubscriptionStore(row),
            CredentialsStore((endpoint, creds)),
            services => {
                services.AddSingleton(policy);
                services.Configure<PushHttpOptions>(o => o.RemoteCertificateValidationCallback = (_, cert, _, _) => server.MatchesCert(cert));
            });

        await SendAndVerifyAsync("first", vapidPublic);
        await SendAndVerifyAsync("second", vapidPublic);

        using var rotated   = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var rotatedParams   = rotated.ExportParameters(true);
        var rotatedPublic   = UncompressedPoint(rotatedParams.Q);
        VapidOptions(rotatedPublic, rotatedParams.D!)(provider.GetRequiredService<IOptions<WebPushOptions>>().Value);

        await SendAndVerifyAsync("after rotation", rotatedPublic);

        async Task SendAndVerifyAsync(string message, byte[] expectedKey) {
            await using var scope = provider.CreateAsyncScope();
            var push   = scope.ServiceProvider.GetRequiredService<IPushService>();
            var before = DateTimeOffset.UtcNow;
            var executed = Assert.IsType<PushExecuted>(await push.SendAsync(new PushNotification(
                $"msg-{message}",
                PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, Encoding.UTF8.GetBytes(message)),
                new RecipientTarget("users/one"),
                new PushOptions { Priority = PushPriority.High, TimeToLive = TimeSpan.FromSeconds(300), CollapseKey = "sync-1" })));

            var outcome = Assert.Single(executed.Report.Outcomes);
            Assert.Equal(TransportStatus.Accepted, outcome.Result.Status);
            Assert.Equal(1, outcome.Attempt);
            Assert.Equal("/messages/1", outcome.Result.Receipt);

            var request = await server.NextRequestAsync();
            var ttl     = long.Parse(request.Headers["TTL"]);
            Assert.InRange(ttl, 290, 300);
            Assert.Equal("high", request.Headers["Urgency"]);
            Assert.Equal("sync-1", request.Headers["Topic"]);
            Assert.Equal("aes128gcm", request.ContentEncoding);
            Assert.Equal("application/octet-stream", request.ContentType);

            VerifyVapidJwt(request.Headers["Authorization"], expectedKey, server.Origin, before);
            var plaintext = Decrypt(request.Body, subscriberParams.D!, subscriberPublic, authSecret);
            Assert.Equal(message, Encoding.UTF8.GetString(plaintext));
        }
    }

    [Theory]
    [InlineData("text")]
    [InlineData("binary")]
    [InlineData("json")]
    public async Task Immediate_And_Scheduled_Messages_Decrypt_To_The_Same_Bytes(string kind) {
        using var vapid        = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var subscriber   = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var json         = JsonDocument.Parse("""{ "label" : "caf\u00e9" }""");
        var vapidKey           = vapid.ExportParameters(true);
        var subscriberKey      = subscriber.ExportParameters(true);
        var subscriberPublic   = UncompressedPoint(subscriberKey.Q);
        var authSecret         = RandomNumberGenerator.GetBytes(16);

        (PushContent content, byte[] expected) = kind switch {
            "text"   => (PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "plain é"u8), "plain é"u8.ToArray()),
            "binary" => (PushContent.FromBytes(PushConstants.Content.Bytes, PushConstants.MediaTypes.OctetStream, [0, 255, 1]), new byte[] { 0, 255, 1 }),
            _        => (PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, """{ "label" : "caf\u00e9" }"""u8), """{ "label" : "caf\u00e9" }"""u8.ToArray()),
        };

        await using var server = await IsolatedHttpsPushService.StartAsync();
        var policy             = new PushDestinationPolicy()
            .AllowInternalDestination("127.0.0.1", server.Port, IPAddress.Loopback)
            .AllowDestination(server.Endpoint);

        JobContext? pending = null;
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        scheduler.Setup(s => s.TriggerAsync<PushDispatchJob>(It.IsAny<JobContext>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                 .Callback<JobContext, AdviceContext, CancellationToken>((job, _, _) => pending = job)
                 .ReturnsAsync(new SchemataJobExecution { Uid = Guid.NewGuid(), CanonicalName = "operations/push", State = ExecutionState.Pending });

        await using var host = await ManagedPushHost.StartAsync(
            schema => schema.UsePush().AddWebPush(VapidOptions(UncompressedPoint(vapidKey.Q), vapidKey.D!)), services => {
                services.AddSingleton(policy);
                services.Configure<PushHttpOptions>(o => o.RemoteCertificateValidationCallback = (_, cert, _, _) => server.MatchesCert(cert));
                services.AddSingleton(scheduler.Object);
            });
        await host.EnrollAsync(WebPushConstants.Provider, "browser-1", server.Endpoint.OriginalString,
            credentials: new() { ["p256dh"] = Base64UrlEncoder.Encode(subscriberPublic), ["auth"] = Base64UrlEncoder.Encode(authSecret) },
            owner: "users/one");

        var notification = new PushNotification(
            $"notif-{kind}",
            content,
            new RecipientTarget("users/one", "invoice.paid"),
            new PushOptions { CollapseKey = "invoice-latest" });

        await using (var immediateScope = host.Services.CreateAsyncScope()) {
            var push      = immediateScope.ServiceProvider.GetRequiredService<IPushService>();
            var immediate = Assert.IsType<PushExecuted>(await push.SendAsync(notification));
            Assert.Equal(TransportStatus.Accepted, Assert.Single(immediate.Report.Outcomes).Result.Status);
            var first = await server.NextRequestAsync();
            Assert.Equal(expected, Decrypt(first.Body, subscriberKey.D!, subscriberPublic, authSecret));
            Assert.Equal("invoice-latest", first.Headers["Topic"]);

            var accepted = Assert.IsType<PushAccepted>(await push.ScheduleAsync(notification, DateTimeOffset.UtcNow.AddHours(1)));
            Assert.Equal("operations/push", accepted.Operation.CanonicalName);
            Assert.Equal(1, server.Count);
        }

        Assert.NotNull(pending);
        await using (var execScope = host.Services.CreateAsyncScope()) {
            pending.Execution = new SchemataJobExecution { Uid = Guid.NewGuid(), Attempt = 1, State = ExecutionState.Running };
            await new PushDispatchJob().ExecuteAsync(pending, new AdviceContext(execScope.ServiceProvider), CancellationToken.None);
            var later = await server.NextRequestAsync();
            Assert.Equal(expected, Decrypt(later.Body, subscriberKey.D!, subscriberPublic, authSecret));
            Assert.Equal("invoice-latest", later.Headers["Topic"]);
            var report = JsonSerializer.Deserialize<PushReport>(pending.Execution.Output!, SchemataJson.Default)!;
            Assert.Equal(TransportStatus.Accepted, Assert.Single(report.Outcomes).Result.Status);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Endpoint_Timeout_Is_Local_And_Caller_Cancellation_Preserves_Known_Outcomes(bool cancelDispatch) {
        using var vapid        = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var subscriber   = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var cancellation = new CancellationTokenSource();
        var vapidKey           = vapid.ExportParameters(true);
        var publicKey          = Base64UrlEncoder.Encode(UncompressedPoint(subscriber.ExportParameters(false).Q));
        var authSecret         = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(16));
        var creds              = new WebPushCredentials(publicKey, authSecret);

        var endpoints = new[] { "accepted", "timeout", "rejected", "expired" }
            .Select(key => (
                Endpoint: new PushEndpoint(WebPushConstants.Provider, "pushSubscriptions/" + key, Guid.NewGuid()),
                Uri: new Uri("https://push.example/" + key)))
            .ToArray();
        var rows = endpoints.Select(item => Subscription(item.Endpoint, item.Uri)).ToArray();
        var calls = new List<string>();

        var http = ManagedPushHost.HttpFactory((request, token) => {
            var path = request.RequestUri!.AbsolutePath;
            calls.Add(path);
            switch (path) {
                case "/accepted":
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created) {
                        Headers = { Location = new Uri("/messages/receipt", UriKind.Relative) },
                    });
                case "/timeout":
                    if (cancelDispatch) {
                        using var received = new HttpResponseMessage(HttpStatusCode.Gone);
                        var evidence = new PushResponseBodyException(received, PushResponseBodyFailure.Interrupted);
                        cancellation.Cancel();
                        return Task.FromException<HttpResponseMessage>(new OperationCanceledException(
                            "Caller canceled the body read.", evidence, token));
                    }
                    return Task.FromException<HttpResponseMessage>(new TaskCanceledException("endpoint deadline"));
                case "/rejected":
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
                default:
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Gone));
            }
        });

        await using var provider = BuildServices(
            VapidOptions(UncompressedPoint(vapidKey.Q), vapidKey.D!),
            SubscriptionStore(rows),
            CredentialsStore(endpoints.Select(item => (item.Endpoint, creds)).ToArray()),
            services => services.AddSingleton(http));

        await using var scope = provider.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();
        var sending = push.SendAsync(new PushNotification(
            "n-four",
            PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "notice"u8),
            new RecipientTarget("users/one"),
            PushOptions.Default), cancellation.Token).AsTask();

        if (cancelDispatch) {
            var canceled = await Assert.ThrowsAsync<PushExecutionCanceledException>(() => sending);
            Assert.Equal(cancellation.Token, canceled.CancellationToken);
            var accepted = Assert.Single(canceled.PartialReport.Outcomes);
            Assert.Equal(TransportStatus.Accepted, accepted.Result.Status);
            Assert.Equal("/messages/receipt", accepted.Result.Receipt);
            Assert.Equal(["/accepted", "/timeout"], calls);
            return;
        }

        var executed = Assert.IsType<PushExecuted>(await sending);
        Assert.Equal(PushSummary.Unknown, executed.Report.Summary);
        Assert.Collection(executed.Report.Outcomes,
            v => Assert.Equal(("pushSubscriptions/accepted", TransportStatus.Accepted, "/messages/receipt", (int?)1),
                (v.Endpoint.Reference, v.Result.Status, v.Result.Receipt, v.Attempt)),
            v => Assert.Equal(("pushSubscriptions/timeout", TransportStatus.Unknown, (int?)1),
                (v.Endpoint.Reference, v.Result.Status, v.Attempt)),
            v => Assert.Equal(("pushSubscriptions/rejected", TransportStatus.Rejected, (int?)1),
                (v.Endpoint.Reference, v.Result.Status, v.Attempt)),
            v => Assert.Equal(("pushSubscriptions/expired", TransportStatus.Expired, (int?)1),
                (v.Endpoint.Reference, v.Result.Status, v.Attempt)));
        Assert.Equal(["/accepted", "/timeout", "/rejected", "/expired"], calls);
    }

    [Theory]
    [InlineData("sw.raw.v1", "application/json")]
    [InlineData("cloudevents.event.v1", "application/cloudevents+json")]
    [InlineData(PushConstants.Content.Text, "application/json")]
    [InlineData(PushConstants.Content.Bytes, "text/plain; charset=utf-8")]
    [InlineData(PushConstants.Content.Json, "application/vnd.invoice+json")]
    [InlineData(PushConstants.Content.Json, "application/json; charset=utf-8")]
    public async Task Reject_Foreign_Contracts_And_MediaType_Mismatches_Before_Reading_Credentials_Or_Sending(
        string contract,
        string mediaType
    ) {
        using var vapid = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var vapidKey    = vapid.ExportParameters(true);
        var endpoint    = new PushEndpoint(WebPushConstants.Provider, "pushSubscriptions/s1", Guid.NewGuid());
        var row         = Subscription(endpoint, new Uri("https://push.example/s1"));

        var creds = new Mock<IWebPushCredentials>(MockBehavior.Strict);
        var sends = 0;
        var http = ManagedPushHost.HttpFactory((_, _) => {
            Interlocked.Increment(ref sends);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
        });

        await using var provider = BuildServices(
            VapidOptions(UncompressedPoint(vapidKey.Q), vapidKey.D!),
            SubscriptionStore(row),
            creds.Object,
            services => services.AddSingleton(http));

        await using var scope = provider.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();
        var executed = Assert.IsType<PushExecuted>(await push.SendAsync(new PushNotification(
            "n-foreign",
            new PushContent(contract, mediaType, "{\"event\":\"x\"}"u8.ToArray()),
            new FixedTarget([new(endpoint.Reference, endpoint.Version)]),
            PushOptions.Default)));

        var outcome = Assert.Single(executed.Report.Outcomes);
        Assert.Equal(TransportStatus.Rejected, outcome.Result.Status);
        Assert.Equal("unsupported_content", outcome.Result.Reason);
        Assert.Null(outcome.Attempt);
        Assert.Null(outcome.StartedAt);
        creds.VerifyNoOtherCalls();
        Assert.Equal(0, sends);
    }

    [Fact]
    public async Task Reject_Plaintext_Http_Endpoint_Revoked_Binding_Oversized_Payload_And_Missing_Vapid_Without_Sending() {
        using var vapid      = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var subscriber = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var vapidKey         = vapid.ExportParameters(true);
        var creds = new WebPushCredentials(
            Base64UrlEncoder.Encode(UncompressedPoint(subscriber.ExportParameters(false).Q)),
            Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(16)));

        var httpEndpoint  = new PushEndpoint(WebPushConstants.Provider, "pushSubscriptions/http", Guid.NewGuid());
        var httpsEndpoint = new PushEndpoint(WebPushConstants.Provider, "pushSubscriptions/https", Guid.NewGuid());
        var staleEndpoint = new PushEndpoint(WebPushConstants.Provider, "pushSubscriptions/https", Guid.NewGuid());

        var rows = new[] {
            Subscription(httpEndpoint, new Uri("http://127.0.0.1:9999/push")),
            Subscription(httpsEndpoint, new Uri("https://push.example/ok")),
        };
        var httpCalls = 0;
        var http = ManagedPushHost.HttpFactory((_, _) => {
            Interlocked.Increment(ref httpCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
        });

        await using var provider = BuildServices(
            VapidOptions(UncompressedPoint(vapidKey.Q), vapidKey.D!),
            SubscriptionStore(rows),
            CredentialsStore((httpEndpoint, creds), (httpsEndpoint, creds)),
            services => services.AddSingleton(http));

        await using var scope = provider.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();

        // 1. Plaintext http:// endpoint -> Rejected preflight, zero sends.
        var httpResult = Assert.IsType<PushExecuted>(await push.SendAsync(new PushNotification(
            "n-http", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "blocked"u8), new FixedTarget([new(httpEndpoint.Reference, httpEndpoint.Version)]), PushOptions.Default)));
        var httpOutcome = Assert.Single(httpResult.Report.Outcomes);
        Assert.Equal(TransportStatus.Rejected, httpOutcome.Result.Status);
        Assert.Equal("invalid_endpoint_uri", httpOutcome.Result.Reason);
        Assert.Null(httpOutcome.Attempt);

        // The previously selected version no longer resolves when the transport reads it.
        var now = TimeProvider.System.GetUtcNow();
        var transport = scope.ServiceProvider.GetRequiredKeyedService<IPushTransport>(WebPushConstants.Provider);
        var stale = await transport.TrySendAsync(new(new PushDelivery("stale-delivery", "n-stale", staleEndpoint,
            PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "stale"u8), now.AddMinutes(1), PushOptions.Default), 1, now));
        Assert.Equal(TransportStatus.Revoked, Assert.IsType<PushNotSent>(stale).Status);

        // 3. Oversized payload (>3993 bytes) -> Rejected preflight, zero sends.
        var overResult = Assert.IsType<PushExecuted>(await push.SendAsync(new PushNotification(
            "n-over", PushContent.FromBytes(PushConstants.Content.Bytes, PushConstants.MediaTypes.OctetStream, new byte[WebPushEncryption.MaxPayloadLength + 1]), new FixedTarget([new(httpsEndpoint.Reference, httpsEndpoint.Version)]), PushOptions.Default)));
        var overOutcome = Assert.Single(overResult.Report.Outcomes);
        Assert.Equal(TransportStatus.Rejected, overOutcome.Result.Status);
        Assert.Equal("payload_too_large", overOutcome.Result.Reason);
        Assert.Null(overOutcome.Attempt);

        // 4. Missing VAPID keys -> Rejected preflight, zero sends.
        await using var noVapidProvider = BuildServices(_ => { }, SubscriptionStore(rows), CredentialsStore((httpsEndpoint, creds)), services => services.AddSingleton(http));
        await using var noVapidScope    = noVapidProvider.CreateAsyncScope();
        var noVapidResult = Assert.IsType<PushExecuted>(await noVapidScope.ServiceProvider.GetRequiredService<IPushService>().SendAsync(new PushNotification(
            "n-novapid", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "hi"u8), new FixedTarget([new(httpsEndpoint.Reference, httpsEndpoint.Version)]), PushOptions.Default)));
        var noVapidOutcome = Assert.Single(noVapidResult.Report.Outcomes);
        Assert.Equal(TransportStatus.Rejected, noVapidOutcome.Result.Status);
        Assert.Equal("missing_vapid_configuration", noVapidOutcome.Result.Reason);
        Assert.Null(noVapidOutcome.Attempt);

        Assert.Equal(0, httpCalls);
    }

    [Fact]
    public async Task Map_Throttled_And_Server_Errors_With_RetryAfter_And_Strip_Absolute_Location_Receipts() {
        using var vapid      = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var subscriber = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var vapidKey         = vapid.ExportParameters(true);
        var creds = new WebPushCredentials(
            Base64UrlEncoder.Encode(UncompressedPoint(subscriber.ExportParameters(false).Q)),
            Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(16)));

        var epOk  = new PushEndpoint(WebPushConstants.Provider, "pushSubscriptions/ok", Guid.NewGuid());
        var ep429 = new PushEndpoint(WebPushConstants.Provider, "pushSubscriptions/429", Guid.NewGuid());
        var ep503 = new PushEndpoint(WebPushConstants.Provider, "pushSubscriptions/503", Guid.NewGuid());
        var ep502 = new PushEndpoint(WebPushConstants.Provider, "pushSubscriptions/502", Guid.NewGuid());
        var ep504 = new PushEndpoint(WebPushConstants.Provider, "pushSubscriptions/504", Guid.NewGuid());
        var rows = new[] {
            Subscription(epOk, new Uri("https://push.example/ok")),
            Subscription(ep429, new Uri("https://push.example/429")),
            Subscription(ep503, new Uri("https://push.example/503")),
            Subscription(ep502, new Uri("https://push.example/502")),
            Subscription(ep504, new Uri("https://push.example/504")),
        };

        var now  = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        var http = ManagedPushHost.HttpFactory((req, _) => req.RequestUri!.AbsolutePath switch {
            "/ok" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created) {
                Headers = { Location = new Uri("https://push.example/secret-receipt?token=xyz") },
            }),
            "/429" => Task.FromException<HttpResponseMessage>(IncompleteResponse(HttpStatusCode.TooManyRequests, 45, PushResponseBodyFailure.Interrupted)),
            "/502" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)),
            "/504" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.GatewayTimeout)),
            _ => Task.FromException<HttpResponseMessage>(IncompleteResponse(HttpStatusCode.ServiceUnavailable, 15, PushResponseBodyFailure.TooLarge)),
        });

        await using var provider = BuildServices(
            VapidOptions(UncompressedPoint(vapidKey.Q), vapidKey.D!),
            SubscriptionStore(rows),
            CredentialsStore((epOk, creds), (ep429, creds), (ep503, creds), (ep502, creds), (ep504, creds)),
            services => {
                services.AddSingleton<TimeProvider>(new FixedTimeProvider(now));
                services.AddSingleton(http);
            });

        await using var scope = provider.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();
        var executed = Assert.IsType<PushExecuted>(await push.SendAsync(new PushNotification(
            "n-map", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "hi"u8), new FixedTarget([new(epOk.Reference, epOk.Version), new(ep429.Reference, ep429.Version), new(ep503.Reference, ep503.Version), new(ep502.Reference, ep502.Version), new(ep504.Reference, ep504.Version)]), PushOptions.Default)));

        Assert.Collection(executed.Report.Outcomes,
            ok => {
                Assert.Equal(TransportStatus.Accepted, ok.Result.Status);
                Assert.Null(ok.Result.Receipt); // Absolute Location URL must not leak!
            },
            throttled => {
                Assert.Equal(TransportStatus.TransientFailure, throttled.Result.Status);
                Assert.Equal(now.AddSeconds(45), throttled.Result.RetryAt);
            },
            unavailable => {
                Assert.Equal(TransportStatus.TransientFailure, unavailable.Result.Status);
                Assert.Equal(now.AddSeconds(15), unavailable.Result.RetryAt);
            },
            badGateway => {
                Assert.Equal(TransportStatus.Unknown, badGateway.Result.Status);
                Assert.NotNull(badGateway.Attempt);
            },
            gatewayTimeout => {
                Assert.Equal(TransportStatus.Unknown, gatewayTimeout.Result.Status);
                Assert.NotNull(gatewayTimeout.Attempt);
            });

        static PushResponseBodyException IncompleteResponse(HttpStatusCode status, int seconds, PushResponseBodyFailure failure) {
            using var response = new HttpResponseMessage(status) {
                Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds)) },
            };
            return new(response, failure);
        }
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(500, "0")]
    [InlineData(2500, "2")]
    public async Task Recalculate_Remaining_Ttl_After_Last_Binding_Read(int remainingMs, string? ttl) {
        using var vapid = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var subscriber = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var vapidKey = vapid.ExportParameters(true);
        var credentials = new WebPushCredentials(
            Base64UrlEncoder.Encode(UncompressedPoint(subscriber.ExportParameters(false).Q)),
            Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(16)));
        var now = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(now);
        var endpoint = new PushEndpoint(WebPushConstants.Provider, "pushSubscriptions/ttl", Guid.NewGuid());
        await using var server = await IsolatedHttpsPushService.StartAsync();
        var row = Subscription(endpoint, server.Endpoint);
        var policy = new PushDestinationPolicy()
            .AllowInternalDestination("127.0.0.1", server.Port, IPAddress.Loopback)
            .AllowDestination(server.Endpoint);
        var bindingReads = 0;
        var subscriptions = new Mock<ISubscriptionTargets>(MockBehavior.Strict);
        subscriptions.Setup(s => s.FindAsync(endpoint, It.IsAny<CancellationToken>())).ReturnsAsync(() => {
            if (++bindingReads == 2) {
                clock.Now = now.AddSeconds(10).AddMilliseconds(-remainingMs);
            }
            return row;
        });
        await using var provider = BuildServices(VapidOptions(UncompressedPoint(vapidKey.Q), vapidKey.D!),
            subscriptions.Object, CredentialsStore((endpoint, credentials)), services => {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton(policy);
                services.Configure<PushHttpOptions>(o => o.RemoteCertificateValidationCallback = (_, cert, _, _) => server.MatchesCert(cert));
            });
        await using var scope = provider.CreateAsyncScope();
        var transport = scope.ServiceProvider.GetRequiredKeyedService<IPushTransport>(WebPushConstants.Provider);
        var delivery = new PushDelivery("d", "n", endpoint, PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "hello"u8),
            now.AddSeconds(10), PushOptions.Default);
        var result = await transport.TrySendAsync(new PushAttempt(delivery, 1, now));
        if (ttl is null) {
            Assert.Equal(TransportStatus.Expired, Assert.IsType<PushNotSent>(result).Status);
            Assert.Equal(0, server.Count);
        } else {
            Assert.Equal(TransportStatus.Accepted, result.Status);
            Assert.Equal(ttl, (await server.NextRequestAsync()).Headers["TTL"]);
            Assert.Equal(1, server.Count);
        }
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(2500, "2")]
    public async Task Recheck_Expiry_And_Use_The_Remaining_Ttl_After_Waiting_For_An_Http_Slot(int remainingMs, string? ttl) {
        using var vapid = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var subscriber = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var vapidKey = vapid.ExportParameters(true);
        var credentials = new WebPushCredentials(
            Base64UrlEncoder.Encode(UncompressedPoint(subscriber.ExportParameters(false).Q)),
            Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(16)));
        var now = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(now);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await IsolatedHttpsPushService.StartAsync(hold: release.Task);
        var heldUri = new Uri($"{server.Origin}/hold");
        var endpoint = new PushEndpoint(WebPushConstants.Provider, "pushSubscriptions/wait", Guid.NewGuid());
        var bindingReads = 0;
        var row = Subscription(endpoint, server.Endpoint);
        var subscriptions = new Mock<ISubscriptionTargets>(MockBehavior.Strict);
        subscriptions.Setup(s => s.FindAsync(endpoint, It.IsAny<CancellationToken>())).ReturnsAsync(() => {
            bindingReads++;
            return row;
        });
        UseSelectedBinding(subscriptions, endpoint);
        var policy = new PushDestinationPolicy()
            .AllowInternalDestination("127.0.0.1", server.Port, IPAddress.Loopback)
            .AllowDestination(heldUri)
            .AllowDestination(server.Endpoint);
        await using var root = BuildServices(VapidOptions(UncompressedPoint(vapidKey.Q), vapidKey.D!),
            subscriptions.Object, CredentialsStore((endpoint, credentials)), services => {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton(policy);
                services.Configure<PushHttpOptions>(o => {
                    o.MaxConcurrentRequests = 1;
                    o.ConcurrencyAcquireTimeout = TimeSpan.FromSeconds(10);
                    o.RemoteCertificateValidationCallback = (_, cert, _, _) => server.MatchesCert(cert);
                });
            });
        await using var scope = root.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();
        using var client = scope.ServiceProvider.GetRequiredService<IHttpClientFactory>().CreateClient(PushConstants.HttpClientName);
        using var heldRequest = new HttpRequestMessage(HttpMethod.Post, heldUri);
        var held = client.SendAsync(heldRequest);
        try {
            await server.NextRequestAsync();
            var sending = push.SendAsync(new PushNotification("wait", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "hello"u8),
                new FixedTarget([new(endpoint.Reference, endpoint.Version)]), new PushOptions { TimeToLive = TimeSpan.FromSeconds(10) })).AsTask();
            var completedWhileHeld = sending.IsCompleted;
            var readsWhileHeld = bindingReads;
            clock.Now = now.AddSeconds(10).AddMilliseconds(-remainingMs);
            release.SetResult();

            var executed = Assert.IsType<PushExecuted>(await sending);
            Assert.False(completedWhileHeld);
            Assert.Equal(3, readsWhileHeld);
            var outcome = Assert.Single(executed.Report.Outcomes);
            if (ttl is null) {
                Assert.Equal(TransportStatus.Expired, Assert.IsType<PushNotSent>(outcome.Result).Status);
                Assert.Equal("ttl_elapsed", outcome.Result.Reason);
                Assert.Null(outcome.Attempt);
                Assert.Null(outcome.StartedAt);
                Assert.Equal(1, server.Count);
            } else {
                Assert.Equal(TransportStatus.Accepted, outcome.Result.Status);
                Assert.Equal(1, outcome.Attempt);
                Assert.Equal(ttl, (await server.NextRequestAsync()).Headers["TTL"]);
                Assert.Equal(2, server.Count);
            }
        } finally {
            release.TrySetResult();
            using var response = await held;
        }
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(0, true)]
    public async Task Preflight_Read_Failure_Does_Not_Create_A_Send_Attempt(int failingRead, bool cancel) {
        using var vapid = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var subscriber = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var cts = new CancellationTokenSource();
        var vapidKey = vapid.ExportParameters(true);
        var subscriberKeys = new WebPushCredentials(
            Base64UrlEncoder.Encode(UncompressedPoint(subscriber.ExportParameters(false).Q)),
            Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(16)));
        var now = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(now);
        var endpoint = new PushEndpoint(WebPushConstants.Provider, "pushSubscriptions/binding", Guid.NewGuid());
        var row = Subscription(endpoint, new Uri("https://push.example/binding"));
        var reads = 0;
        var subscriptions = new Mock<ISubscriptionTargets>(MockBehavior.Strict);
        subscriptions.Setup(s => s.FindAsync(endpoint, cts.Token)).ReturnsAsync(() => {
            if (++reads == failingRead) {
                if (cancel) cts.Cancel();
                throw new IOException("Binding unavailable.");
            }
            return row;
        });
        UseSelectedBinding(subscriptions, endpoint);
        var credentials = new Mock<IWebPushCredentials>(MockBehavior.Strict);
        credentials.Setup(c => c.GetAsync(endpoint, cts.Token)).ReturnsAsync(() => {
            if (failingRead == 0) {
                cts.Cancel();
                throw new IOException("Credentials unavailable.");
            }
            clock.Now = now.AddSeconds(10);
            return subscriberKeys;
        });
        var preflightCalls = 0;
        var http = ManagedPushHost.HttpFactory((_, _) => {
            Interlocked.Increment(ref preflightCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
        });
        await using var root = BuildServices(VapidOptions(UncompressedPoint(vapidKey.Q), vapidKey.D!),
            subscriptions.Object, credentials.Object, services => {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton(http);
            });
        await using var scope = root.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();
        var notification = new PushNotification("binding-error", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "hello"u8),
            new FixedTarget([new(endpoint.Reference, endpoint.Version)]), new PushOptions { TimeToLive = TimeSpan.FromSeconds(10) });

        if (cancel) {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => push.SendAsync(notification, cts.Token).AsTask());
            Assert.Equal(cts.Token, error.CancellationToken);
        } else {
            var executed = Assert.IsType<PushExecuted>(await push.SendAsync(notification, cts.Token));
            var outcome = Assert.Single(executed.Report.Outcomes);
            var notSent = Assert.IsType<PushNotSent>(outcome.Result);
            Assert.Equal(TransportStatus.Rejected, notSent.Status);
            Assert.Equal("target_check_failed", notSent.Reason);
            Assert.Null(outcome.Attempt);
            Assert.Null(outcome.StartedAt);
        }

        Assert.Equal(failingRead == 0 ? 2 : failingRead, reads);
        Assert.Equal(0, preflightCalls);
    }

    private sealed class BrowserDatabase(DbContextOptions<BrowserDatabase> options) : DbContext(options)
    {
        public DbSet<SchemataPushSubscription> Subscriptions => Set<SchemataPushSubscription>();
    }

    private sealed class BrowserOwner<TEntity> : IOwnerResolver<TEntity>
    {
        public ValueTask<string?> ResolveAsync(CancellationToken ct) => ValueTask.FromResult<string?>("users/one");
    }

    private sealed class BrowserSubscriptionName : IRepositoryAddAdvisor<SchemataPushSubscription>
    {
        public int Order => AdviceAddCanonicalName.DefaultOrder - 1;

        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataPushSubscription> repository,
            SchemataPushSubscription row, MutationOptions options, CancellationToken ct) {
            row.Name = row.ProviderKey;
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private static Action<WebPushOptions> VapidOptions(byte[] publicKey, byte[] privateKey) {
        return options => {
            options.Subject         = Subject;
            options.VapidPublicKey  = Base64UrlEncoder.Encode(publicKey);
            options.VapidPrivateKey = Base64UrlEncoder.Encode(privateKey);
        };
    }

    private static SchemataPushSubscription Subscription(PushEndpoint endpoint, Uri uri, PushBindingMaterial? binding = null) {
        var row = new SchemataPushSubscription {
            Uid            = Guid.NewGuid(),
            Owner          = "users/one",
            CanonicalName  = endpoint.Reference,
            Provider       = endpoint.Provider,
            ProviderKey    = endpoint.Reference,
            BindingVersion = endpoint.Version,
        };
        var protection = new PushBindingProtection(BindingProtection);
        row.ProtectedBinding = protection.ProtectBinding(row, binding ?? new(uri.AbsoluteUri));
        return row;
    }

    private static void UseSelectedBinding(Mock<ISubscriptionTargets> subscriptions, PushEndpoint endpoint) {
        subscriptions.Setup(source => source.ResolveAsync(It.IsAny<FixedTarget>(), It.IsAny<ImmutableArray<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((FixedTarget target, ImmutableArray<string> providers, CancellationToken _) =>
                target.Endpoints.Contains(new SubscriptionRef(endpoint.Reference, endpoint.Version)) && providers.Contains(endpoint.Provider)
                    ? [endpoint] : []);
        subscriptions.Setup(source => source.CheckAsync(endpoint, It.IsAny<PushTarget?>(), It.IsAny<CancellationToken>()))
            .Returns(async (PushEndpoint bound, PushTarget? _, CancellationToken ct) =>
                await subscriptions.Object.FindAsync(bound, ct) is null ? TransportStatus.Revoked : (TransportStatus?)null);
    }

    private static ISubscriptionTargets SubscriptionStore(params SchemataPushSubscription[] rows) {
        var mock = new Mock<ISubscriptionTargets>();
        mock.Setup(s => s.ResolveAsync(It.IsAny<PushTarget>(), WebPushConstants.Provider, It.IsAny<CancellationToken>()))
            .ReturnsAsync((PushTarget target, string _, CancellationToken _) => (IReadOnlyList<PushEndpoint>)rows
                .Where(row => target is RecipientTarget recipient && row.Owner == recipient.Subject)
                .Select(row => new PushEndpoint(row.Provider!, row.CanonicalName!, row.BindingVersion)).ToArray());
        mock.Setup(s => s.ResolveAsync(It.IsAny<FixedTarget>(), It.IsAny<ImmutableArray<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((FixedTarget target, ImmutableArray<string> providers, CancellationToken _) => target.Endpoints
                .SelectMany(reference => rows.Where(row => providers.Contains(row.Provider!) && row.CanonicalName == reference.Subscription
                    && row.BindingVersion == reference.BindingVersion))
                .Select(row => new PushEndpoint(row.Provider!, row.CanonicalName!, row.BindingVersion)).ToImmutableArray());
        mock.Setup(s => s.CheckAsync(It.IsAny<PushEndpoint>(), It.IsAny<PushTarget?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PushEndpoint endpoint, PushTarget? _, CancellationToken _) =>
                rows.Any(row => row.Provider == endpoint.Provider && row.CanonicalName == endpoint.Reference
                    && row.BindingVersion == endpoint.Version) ? (TransportStatus?)null : TransportStatus.Revoked);
        mock.Setup(s => s.FindAsync(It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PushEndpoint ep, CancellationToken _) =>
                rows.SingleOrDefault(r => r.Provider == ep.Provider && r.CanonicalName == ep.Reference && r.BindingVersion == ep.Version));
        return mock.Object;
    }

    private static IWebPushCredentials CredentialsStore(params (PushEndpoint Endpoint, WebPushCredentials Creds)[] entries) {
        var map  = entries.ToDictionary(x => x.Endpoint, x => x.Creds);
        var mock = new Mock<IWebPushCredentials>();
        mock.Setup(c => c.GetAsync(It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PushEndpoint ep, CancellationToken _) => map[ep]);
        return mock.Object;
    }

    private static ServiceProvider BuildServices(
        Action<WebPushOptions>          configure,
        ISubscriptionTargets            subscriptions,
        IWebPushCredentials?            credentials,
        Action<IServiceCollection>?     extra = null
    ) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSchemataPush();
        services.AddSingleton(subscriptions);
        services.AddSingleton(BindingProtection);
        if (credentials is not null) services.AddSingleton(credentials);
        new SchemataPushBuilder(new SchemataOptions(), services).AddWebPush(configure);
        extra?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static byte[] UncompressedPoint(ECPoint point) {
        var result = new byte[65];
        result[0] = 0x04;
        point.X!.CopyTo(result, 1);
        point.Y!.CopyTo(result, 33);
        return result;
    }

    private static void VerifyVapidJwt(string authorization, byte[] expectedPublicKey, string expectedAudience, DateTimeOffset now) {
        Assert.StartsWith("vapid ", authorization);
        var parameters = authorization["vapid ".Length..].Split(", ");
        var token = Assert.Single(parameters, value => value.StartsWith("t=", StringComparison.Ordinal))[2..];
        var key   = Assert.Single(parameters, value => value.StartsWith("k=", StringComparison.Ordinal))[2..];
        Assert.Equal(Base64UrlEncoder.Encode(expectedPublicKey), key);

        var parts = token.Split('.');
        Assert.Equal(3, parts.Length);
        using var header = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(parts[0]));
        Assert.Equal("ES256", header.RootElement.GetProperty("alg").GetString());

        using var verifier = ECDsa.Create(new ECParameters {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new() { X = expectedPublicKey[1..33], Y = expectedPublicKey[33..] },
        });
        Assert.True(verifier.VerifyData(
            Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"),
            Base64UrlEncoder.DecodeBytes(parts[2]),
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        using var payload = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(parts[1]));
        Assert.Equal(expectedAudience, payload.RootElement.GetProperty("aud").GetString());
        Assert.Equal(Subject, payload.RootElement.GetProperty("sub").GetString());
        var expires = DateTimeOffset.FromUnixTimeSeconds(payload.RootElement.GetProperty("exp").GetInt64());
        Assert.InRange(expires, now, now + WebPushOptions.MaxTokenLifetime);
    }

    private static byte[] Decrypt(byte[] body, byte[] receiverPrivate, byte[] receiverPublic, byte[] authSecret) {
        var salt         = body[..16];
        var recordSize   = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(16, 4));
        Assert.Equal((uint)WebPushEncryption.RecordSize, recordSize);
        var senderPublic = body[21..86];
        var record       = body[86..];

        using var receiver = ECDiffieHellman.Create(new ECParameters {
            Curve = ECCurve.NamedCurves.nistP256,
            D     = receiverPrivate,
            Q     = new() { X = receiverPublic[1..33], Y = receiverPublic[33..] },
        });
        using var sender = ECDiffieHellman.Create(new ECParameters {
            Curve = ECCurve.NamedCurves.nistP256,
            Q     = new() { X = senderPublic[1..33], Y = senderPublic[33..] },
        });
        var shared  = receiver.DeriveRawSecretAgreement(sender.PublicKey);
        var keyInfo = new byte[14 + 65 + 65];
        "WebPush: info\0"u8.CopyTo(keyInfo);
        receiverPublic.CopyTo(keyInfo, 14);
        senderPublic.CopyTo(keyInfo, 14 + 65);
        var ikm   = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, authSecret, keyInfo);
        var prk   = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        var cek   = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, "Content-Encoding: nonce\0"u8.ToArray());

        using var aes = new AesGcm(cek, 16);
        var padded    = new byte[record.Length - 16];
        aes.Decrypt(nonce, record[..^16], record[^16..], padded);
        Assert.Equal(0x02, padded[^1]);
        return padded[..^1];
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class IsolatedHttpsPushService : IAsyncDisposable
    {
        private readonly Channel<CapturedRequest> _captured = Channel.CreateUnbounded<CapturedRequest>();
        private readonly WebApplication           _app;
        private readonly X509Certificate2         _cert;
        private int _count;

        public Uri    Endpoint { get; }
        public string Origin   => Endpoint.GetLeftPart(UriPartial.Authority);
        public int    Port     => Endpoint.Port;
        public int    Count    => Volatile.Read(ref _count);

        public sealed record CapturedRequest(IReadOnlyDictionary<string, string> Headers, byte[] Body)
        {
            public string ContentEncoding => Headers.GetValueOrDefault("Content-Encoding", "");
            public string ContentType     => Headers.GetValueOrDefault("Content-Type", "");
        }

        private IsolatedHttpsPushService(WebApplication app, X509Certificate2 cert, Uri endpoint) {
            _app     = app;
            _cert    = cert;
            Endpoint = endpoint;
        }

        public bool MatchesCert(X509Certificate? candidate) =>
            candidate is not null && string.Equals(candidate.GetCertHashString(), _cert.Thumbprint, StringComparison.OrdinalIgnoreCase);

        public static async Task<IsolatedHttpsPushService> StartAsync(int status = 201, Task? hold = null) {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req       = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256);
            var san       = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            req.CertificateExtensions.Add(san.Build());
            var ephemeral = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
            var cert      = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
            ephemeral.Dispose();

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(cert)));
            var app = builder.Build();
            IsolatedHttpsPushService? holder = null;
            app.MapPost("/{**path}", async context => {
                using var memory = new MemoryStream();
                await context.Request.Body.CopyToAsync(memory);
                if (holder is not null) {
                    Interlocked.Increment(ref holder._count);
                    holder._captured.Writer.TryWrite(new(
                        context.Request.Headers.ToDictionary(pair => pair.Key, pair => pair.Value.ToString(), StringComparer.OrdinalIgnoreCase),
                        memory.ToArray()));
                }

                if (hold is not null && context.Request.Path == "/hold") {
                    await hold.WaitAsync(context.RequestAborted);
                }
                context.Response.StatusCode = status;
                if (status == 201) {
                    context.Response.Headers.Location = "/messages/1";
                }
            });
            await app.StartAsync();
            var endpoint = new Uri($"{app.Urls.Single()}/push/abc");
            holder       = new(app, cert, endpoint);
            return holder;
        }

        public async Task<CapturedRequest> NextRequestAsync() {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            return await _captured.Reader.ReadAsync(cts.Token);
        }

        public async ValueTask DisposeAsync() {
            await _app.StopAsync();
            await _app.DisposeAsync();
            _cert.Dispose();
        }
    }
}
