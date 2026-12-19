using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Schemata.Core;
using Schemata.Messaging.Skeleton;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Scheduling;
using Schemata.Push.Scheduling.Features;
using Schemata.Push.Scheduling.Runtime;
using Schemata.Push.Foundation.Builders;
using Schemata.Push.WebPush;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Push.WebPush.Tests;

[Trait("Layer", "Integration")]
public class WebPushTransportShould
{
    private const string Subject = "mailto:ops@example.com";

    [Fact]
    public async Task Repeated_And_Rotated_Vapid_Keys_Sign_Encrypted_Messages_Across_Scopes() {
        using var vapid = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var vapidParameters = vapid.ExportParameters(true);
        var vapidPublic = UncompressedPoint(vapidParameters.Q);

        using var subscriber = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var subscriberParameters = subscriber.ExportParameters(true);
        var subscriberPublic = UncompressedPoint(subscriberParameters.Q);
        var authSecret = RandomNumberGenerator.GetBytes(16);

        await using var server = await LoopbackPushService.StartAsync();
        using var provider = BuildServices(
            VapidOptions(vapidPublic, vapidParameters.D!, allowHttpEndpoints: true),
            Subscriptions(Subscription(server.Endpoint, Base64UrlEncoder.Encode(subscriberPublic), Base64UrlEncoder.Encode(authSecret))),
            out _);
        await SendAndVerifyAsync("first", vapidPublic);
        await SendAndVerifyAsync("second", vapidPublic);

        using var rotated = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var rotatedParameters = rotated.ExportParameters(true);
        var rotatedPublic = UncompressedPoint(rotatedParameters.Q);
        VapidOptions(rotatedPublic, rotatedParameters.D!, allowHttpEndpoints: true)(
            provider.GetRequiredService<IOptions<WebPushOptions>>().Value);
        await SendAndVerifyAsync("after rotation", rotatedPublic);

        async Task SendAndVerifyAsync(string message, byte[] expectedKey) {
            using var scope = provider.CreateScope();
            var transport = scope.ServiceProvider.GetServices<IPushTransport>().Single(value => value.Name == WebPushConstants.Provider);
            var before = DateTimeOffset.UtcNow;
            var result = await transport.TrySendAsync(new(message, new RecipientTarget("users/one")) {
                Options = new() { Priority = PushPriority.High, TimeToLive = TimeSpan.FromSeconds(300), CollapseKey = "sync-1" },
            });

            Assert.Equal(TransportStatus.Sent, result.Status);
            Assert.Equal("/messages/1", result.Provider);

            var request = await server.NextRequestAsync();
            Assert.Equal("300", request.Headers["TTL"]);
            Assert.Equal("high", request.Headers["Urgency"]);
            Assert.Equal("sync-1", request.Headers["Topic"]);
            Assert.Equal("aes128gcm", request.ContentEncoding.ToString());
            Assert.Equal("application/octet-stream", request.ContentType.ToString());

            VerifyVapidJwt(request.Headers["Authorization"], expectedKey, server.Origin, before);
            var plaintext = Decrypt(request.Body, subscriberParameters.D!, subscriberPublic, authSecret);
            Assert.Equal(message, Encoding.UTF8.GetString(plaintext));
        }
    }

    [Theory]
    [InlineData("text")]
    [InlineData("binary")]
    [InlineData("json")]
    public async Task Immediate_And_Scheduled_Messages_Decrypt_To_The_Same_Bytes(string kind) {
        using var vapid = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var subscriber = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var json = JsonDocument.Parse("""{ "label" : "caf\u00e9" }""");
        var vapidKey = vapid.ExportParameters(true);
        var subscriberKey = subscriber.ExportParameters(true);
        var subscriberPublic = UncompressedPoint(subscriberKey.Q);
        var authSecret = RandomNumberGenerator.GetBytes(16);
        (object message, byte[] expected) = kind switch {
            "text" => ((object)"plain é", "plain é"u8.ToArray()),
            "binary" => (new byte[] { 0, 255, 1 }, new byte[] { 0, 255, 1 }),
            _ => (json.RootElement, """{ "label" : "caf\u00e9" }"""u8.ToArray()),
        };
        await using var server = await LoopbackPushService.StartAsync();
        var registrations = new ServiceCollection();
        registrations.AddLogging();
        registrations.AddSingleton(Subscriptions(Subscription(server.Endpoint,
            Base64UrlEncoder.Encode(subscriberPublic), Base64UrlEncoder.Encode(authSecret))).Object);
        registrations.AddSchemataPush();
        new SchemataPushBuilder(new SchemataOptions(), registrations)
            .AddWebPush(VapidOptions(UncompressedPoint(vapidKey.Q), vapidKey.D!, allowHttpEndpoints: true));
        new SchemataPushSchedulingFeature().ConfigureServices(
            registrations, new(), new(), new ConfigurationBuilder().Build(), null!);
        var scheduler = new Mock<IScheduler>();
        JobContext? pending = null;
        scheduler.Setup(value => value.TriggerAsync<PushDispatchJob>(It.IsAny<JobContext>(), It.IsAny<CancellationToken>()))
                 .Callback<JobContext, CancellationToken>((job, _) => pending = job)
                 .ReturnsAsync(new SchemataJobExecution {
                     CanonicalName = "operations/push", State = ExecutionState.Pending,
                 });
        registrations.AddSingleton(scheduler.Object);
        await using var root = registrations.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var context = new PushContext(message, new RecipientTarget("users/one"));

        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var immediate = await dispatcher.SendAsync<SendPushRequest, System.Collections.Immutable.ImmutableArray<TransportResult>>(new(context));
        Assert.Equal(TransportStatus.Sent, Assert.Single(immediate).Status);
        var first = await server.NextRequestAsync();
        Assert.Equal(expected, Decrypt(first.Body, subscriberKey.D!, subscriberPublic, authSecret));

        var schedule = scope.ServiceProvider.GetRequiredService<IScheduledPushService>();
        var submission = await schedule.ScheduleSendAsync(context, DateTimeOffset.UtcNow.AddHours(1));
        Assert.NotNull(submission.Operation);
        Assert.Empty(submission.Results);
        Assert.Equal(1, server.Count);
        Assert.NotNull(pending);
        pending.Execution = new SchemataJobExecution();
        await new PushDispatchJob(scope.ServiceProvider).ExecuteAsync(pending, CancellationToken.None);

        var later = await server.NextRequestAsync();
        Assert.Equal(expected, Decrypt(later.Body, subscriberKey.D!, subscriberPublic, authSecret));
        Assert.NotNull(pending.Execution.Output);
        var outcomes = JsonSerializer.Deserialize<TransportResult[]>(pending.Execution.Output, Schemata.Common.SchemataJson.Default);
        Assert.Equal(TransportStatus.Sent, Assert.Single(outcomes!).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Endpoint_Timeout_Is_Local_And_Caller_Cancellation_Preserves_Known_Outcomes(bool cancelDispatch) {
        using var vapid = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var subscriber = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var cancellation = new CancellationTokenSource();
        var vapidKey = vapid.ExportParameters(true);
        var publicKey = Base64UrlEncoder.Encode(UncompressedPoint(subscriber.ExportParameters(false).Q));
        var authSecret = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(16));
        var rows = new[] { "accepted", "timeout", "rejected", "expired" }.Select(key =>
            Subscription(new Uri("https://push.example/" + key), publicKey, authSecret)).ToArray();
        foreach (var row in rows) row.CanonicalName = "pushSubscriptions/" + new Uri(row.ProviderKey!).AbsolutePath[1..];
        var subscriptions = Subscriptions(rows);
        var calls = new List<string>();
        using var client = new HttpClient(new EndpointHandler((request, token) => {
            var path = request.RequestUri!.AbsolutePath;
            calls.Add(path);
            switch (path) {
                case "/accepted":
                    return new(HttpStatusCode.Created) { Headers = { Location = new Uri("/messages/receipt", UriKind.Relative) } };
                case "/timeout":
                    if (cancelDispatch) {
                        cancellation.Cancel();
                        token.ThrowIfCancellationRequested();
                    }
                    throw new TaskCanceledException("endpoint deadline");
                case "/rejected":
                    return new(HttpStatusCode.BadRequest);
                default:
                    return new(HttpStatusCode.Gone);
            }
        }));
        var clients = Mock.Of<IHttpClientFactory>(value => value.CreateClient(WebPushConstants.HttpClientName) == client);
        var options = new WebPushOptions();
        VapidOptions(UncompressedPoint(vapidKey.Q), vapidKey.D!)(options);
        var transport = new WebPushTransport(subscriptions.Object, clients, Options.Create(options));
        var sending = transport.TrySendAsync(new("notice", new RecipientTarget("users/one")), cancellation.Token).AsTask();

        if (cancelDispatch) {
            var cancelled = await Assert.ThrowsAsync<PushDeliveryCanceledException>(() => sending);
            Assert.Equal(cancellation.Token, cancelled.CancellationToken);
            var accepted = Assert.Single(Assert.Single(cancelled.Results).Endpoints);
            Assert.Equal((TransportStatus.Sent, "/messages/receipt", (int?)201), (accepted.Status, accepted.Provider, accepted.StatusCode));
            Assert.Equal(new[] { "/accepted", "/timeout" }, calls);
            return;
        }

        var result = await sending;
        Assert.Equal(TransportStatus.Failed, result.Status);
        Assert.Collection(result.Endpoints,
            value => Assert.Equal(("pushSubscriptions/accepted", TransportStatus.Sent, (int?)201, "/messages/receipt"),
                (value.Subscription, value.Status, value.StatusCode, value.Provider)),
            value => Assert.Equal(("pushSubscriptions/timeout", TransportStatus.Failed, (int?)null),
                (value.Subscription, value.Status, value.StatusCode)),
            value => Assert.Equal(("pushSubscriptions/rejected", TransportStatus.Failed, (int?)400), (value.Subscription, value.Status, value.StatusCode)),
            value => Assert.Equal(("pushSubscriptions/expired", TransportStatus.Expired, (int?)410), (value.Subscription, value.Status, value.StatusCode)));
        Assert.Equal(new[] { "/accepted", "/timeout", "/rejected", "/expired" }, calls);
    }

    private sealed class EndpointHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(send(request, ct));
    }

    [Fact]
    public async Task Reject_Http_Endpoint_By_Default_Without_Sending_Request() {
        using var vapid = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var vapidParameters = vapid.ExportParameters(true);
        using var subscriber = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var subscriberParameters = subscriber.ExportParameters(true);

        await using var server = await LoopbackPushService.StartAsync();
        using var provider = BuildServices(
            VapidOptions(UncompressedPoint(vapidParameters.Q), vapidParameters.D!),
            Subscriptions(Subscription(
                server.Endpoint,
                Base64UrlEncoder.Encode(UncompressedPoint(subscriberParameters.Q)),
                Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(16)))),
            out _);
        using var scope = provider.CreateScope();
        var transport = Assert.IsType<WebPushTransport>(scope.ServiceProvider.GetServices<IPushTransport>().Single(value => value.Name == WebPushConstants.Provider));

        var result = await transport.TrySendAsync(new("blocked", new RecipientTarget("users/one")));

        Assert.Equal(TransportStatus.Failed, result.Status);
        Assert.Contains("HTTPS", result.Error);
        Assert.Equal(0, server.Count);
    }

    [Fact]
    public async Task Allow_Http_Endpoint_When_AllowHttpEndpoints_Is_Enabled() {
        using var vapid = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var vapidParameters = vapid.ExportParameters(true);
        using var subscriber = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var subscriberParameters = subscriber.ExportParameters(true);

        await using var server = await LoopbackPushService.StartAsync();
        using var provider = BuildServices(
            VapidOptions(UncompressedPoint(vapidParameters.Q), vapidParameters.D!, allowHttpEndpoints: true),
            Subscriptions(Subscription(
                server.Endpoint,
                Base64UrlEncoder.Encode(UncompressedPoint(subscriberParameters.Q)),
                Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(16)))),
            out _);
        using var scope = provider.CreateScope();
        var transport = Assert.IsType<WebPushTransport>(scope.ServiceProvider.GetServices<IPushTransport>().Single(value => value.Name == WebPushConstants.Provider));

        var result = await transport.TrySendAsync(new("allowed", new RecipientTarget("users/one")));

        Assert.Equal(TransportStatus.Sent, result.Status);
        Assert.Equal(1, server.Count);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(410)]
    public async Task Report_Expired_Subscription_As_Expired(int status) {
        using var vapid = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var vapidParameters = vapid.ExportParameters(true);
        using var subscriber = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var subscriberParameters = subscriber.ExportParameters(true);

        await using var server = await LoopbackPushService.StartAsync(status);
        using var provider = BuildServices(
            VapidOptions(UncompressedPoint(vapidParameters.Q), vapidParameters.D!, allowHttpEndpoints: true),
            Subscriptions(Subscription(
                server.Endpoint,
                Base64UrlEncoder.Encode(UncompressedPoint(subscriberParameters.Q)),
                Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(16)))),
            out _);
        using var scope = provider.CreateScope();
        var transport = Assert.IsType<WebPushTransport>(scope.ServiceProvider.GetServices<IPushTransport>().Single(value => value.Name == WebPushConstants.Provider));

        var result = await transport.TrySendAsync(new("gone", new RecipientTarget("users/one")));

        Assert.Equal(TransportStatus.Expired, result.Status);
        Assert.Contains("expired", result.Error);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    public async Task Report_Server_Error_As_Failed(int status) {
        using var vapid = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var vapidParameters = vapid.ExportParameters(true);
        using var subscriber = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var subscriberParameters = subscriber.ExportParameters(true);

        await using var server = await LoopbackPushService.StartAsync(status);
        using var provider = BuildServices(
            VapidOptions(UncompressedPoint(vapidParameters.Q), vapidParameters.D!, allowHttpEndpoints: true),
            Subscriptions(Subscription(
                server.Endpoint,
                Base64UrlEncoder.Encode(UncompressedPoint(subscriberParameters.Q)),
                Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(16)))),
            out _);
        using var scope = provider.CreateScope();
        var transport = Assert.IsType<WebPushTransport>(scope.ServiceProvider.GetServices<IPushTransport>().Single(value => value.Name == WebPushConstants.Provider));

        var result = await transport.TrySendAsync(new("error", new RecipientTarget("users/one")));

        Assert.Equal(TransportStatus.Failed, result.Status);
        Assert.Contains(status.ToString(), result.Error);
    }

    [Fact]
    public async Task Skip_When_The_Recipient_Has_No_WebPush_Subscription() {
        using var vapid = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var vapidParameters = vapid.ExportParameters(true);

        using var provider = BuildServices(VapidOptions(UncompressedPoint(vapidParameters.Q), vapidParameters.D!), Subscriptions(), out _);
        using var scope = provider.CreateScope();
        var transport = Assert.IsType<WebPushTransport>(scope.ServiceProvider.GetServices<IPushTransport>().Single(value => value.Name == WebPushConstants.Provider));

        var result = await transport.TrySendAsync(new("hello", new RecipientTarget("users/nobody")));

        Assert.Equal(TransportStatus.Skipped, result.Status);
    }

    [Fact]
    public async Task Skip_Non_Recipient_Targets() {
        using var vapid = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var vapidParameters = vapid.ExportParameters(true);
        var subscriptions = Subscriptions();

        using var provider = BuildServices(VapidOptions(UncompressedPoint(vapidParameters.Q), vapidParameters.D!), subscriptions, out _);
        using var scope = provider.CreateScope();
        var transport = Assert.IsType<WebPushTransport>(scope.ServiceProvider.GetServices<IPushTransport>().Single(value => value.Name == WebPushConstants.Provider));

        var result = await transport.TrySendAsync(new("hello", new ChannelTarget("general")));

        Assert.Equal(TransportStatus.Skipped, result.Status);
        subscriptions.Verify(
            value => value.GetForOwnerAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Refuse_Payloads_Beyond_The_Rfc8291_Single_Record_Limit() {
        using var vapid = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var vapidParameters = vapid.ExportParameters(true);
        using var subscriber = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var subscriberParameters = subscriber.ExportParameters(true);

        await using var server = await LoopbackPushService.StartAsync();
        using var provider = BuildServices(
            VapidOptions(UncompressedPoint(vapidParameters.Q), vapidParameters.D!, allowHttpEndpoints: true),
            Subscriptions(Subscription(
                server.Endpoint,
                Base64UrlEncoder.Encode(UncompressedPoint(subscriberParameters.Q)),
                Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(16)))),
            out _);
        using var scope = provider.CreateScope();
        var transport = Assert.IsType<WebPushTransport>(scope.ServiceProvider.GetServices<IPushTransport>().Single(value => value.Name == WebPushConstants.Provider));

        var result = await transport.TrySendAsync(new(new byte[WebPushEncryption.MaxPayloadLength + 1], new RecipientTarget("users/one")));

        Assert.Equal(TransportStatus.Failed, result.Status);
        Assert.Equal(0, server.Count);
    }

    [Fact]
    public async Task Report_Missing_Vapid_Keys_As_Failed() {
        using var provider = BuildServices(_ => { }, Subscriptions(), out _);
        using var scope = provider.CreateScope();
        var transport = Assert.IsType<WebPushTransport>(scope.ServiceProvider.GetServices<IPushTransport>().Single(value => value.Name == WebPushConstants.Provider));

        var result = await transport.TrySendAsync(new("hello", new RecipientTarget("users/one")));

        Assert.Equal(TransportStatus.Failed, result.Status);
        Assert.Contains("VAPID", result.Error);
    }

    private static Action<WebPushOptions> VapidOptions(byte[] publicKey, byte[] privateKey, bool allowHttpEndpoints = false) {
        return options => {
            options.Subject            = Subject;
            options.VapidPublicKey     = Base64UrlEncoder.Encode(publicKey);
            options.VapidPrivateKey    = Base64UrlEncoder.Encode(privateKey);
            options.AllowHttpEndpoints = allowHttpEndpoints;
        };
    }

    private static SchemataPushSubscription Subscription(Uri endpoint, string publicKey, string authSecret) {
        return new() {
            Provider    = WebPushConstants.Provider,
            ProviderKey = endpoint.ToString(),
            Metadata = new() {
                [WebPushConstants.PublicKeyMetadata]   = publicKey,
                [WebPushConstants.AuthSecretMetadata] = authSecret,
            },
        };
    }

    private static Mock<IPushSubscriptionManager> Subscriptions(params SchemataPushSubscription[] rows) {
        var mock = new Mock<IPushSubscriptionManager>();
        mock.Setup(value => value.GetForOwnerAsync(It.IsAny<string>(), WebPushConstants.Provider, It.IsAny<CancellationToken>()))
            .Returns(() => Enumerate());

        async IAsyncEnumerable<SchemataPushSubscription> Enumerate() {
            foreach (var row in rows) {
                yield return row;
            }
        }

        return mock;
    }

    private static ServiceProvider BuildServices(
        Action<WebPushOptions>          configure,
        Mock<IPushSubscriptionManager>  subscriptions,
        out Mock<IPushTransport>        other
    ) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(subscriptions.Object);
        other = new Mock<IPushTransport>();
        services.AddSingleton(other.Object);
        new SchemataPushBuilder(new SchemataOptions(), services).AddWebPush(configure);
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
            Q = new() {
                X = expectedPublicKey[1..33],
                Y = expectedPublicKey[33..],
            },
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
            Q = new() {
                X = receiverPublic[1..33],
                Y = receiverPublic[33..],
            },
        });
        using var sender = ECDiffieHellman.Create(new ECParameters {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new() {
                X = senderPublic[1..33],
                Y = senderPublic[33..],
            },
        });
        var shared = receiver.DeriveRawSecretAgreement(sender.PublicKey);

        // RFC 8291 section 3.3: key_info = "WebPush: info" || 0x00 || ua_public || as_public.
        var keyInfo = new byte[14 + 65 + 65];
        "WebPush: info\0"u8.CopyTo(keyInfo);
        receiverPublic.CopyTo(keyInfo, 14);
        senderPublic.CopyTo(keyInfo, 14 + 65);
        var ikm = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, authSecret, keyInfo);

        var prk   = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        var cek   = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, "Content-Encoding: nonce\0"u8.ToArray());

        using var aes = new AesGcm(cek, 16);
        var padded = new byte[record.Length - 16];
        aes.Decrypt(nonce, record[..^16], record[^16..], padded);
        Assert.Equal(0x02, padded[^1]);
        return padded[..^1];
    }

    private sealed class LoopbackPushService : IAsyncDisposable
    {
        private readonly System.Threading.Channels.Channel<CapturedRequest> _captured =
            System.Threading.Channels.Channel.CreateUnbounded<CapturedRequest>();
        private WebApplication _app = null!;
        private int _count;

        public Uri Endpoint { get; private set; } = null!;

        public string Origin => Endpoint.GetLeftPart(UriPartial.Authority);

        public int Count => _count;

        public sealed record CapturedRequest(IReadOnlyDictionary<string, string> Headers, byte[] Body)
        {
            public string ContentEncoding => Headers.GetValueOrDefault("Content-Encoding", "");

            public string ContentType => Headers.GetValueOrDefault("Content-Type", "");
        }

        public static async Task<LoopbackPushService> StartAsync(int status = 201) {
            var service = new LoopbackPushService();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = ["--urls", "http://127.0.0.1:0"] });
            service._app = builder.Build();
            service._app.MapPost("/{**path}", async context => {
                using var memory = new MemoryStream();
                await context.Request.Body.CopyToAsync(memory);
                Interlocked.Increment(ref service._count);
                service._captured.Writer.TryWrite(new(
                    context.Request.Headers.ToDictionary(pair => pair.Key, pair => pair.Value.ToString(), StringComparer.OrdinalIgnoreCase),
                    memory.ToArray()));
                context.Response.StatusCode = status;
                if (status == 201) {
                    context.Response.Headers.Location = "/messages/1";
                }
            });
            await service._app.StartAsync();
            service.Endpoint = new Uri($"{service._app.Urls.Single()}/push/abc");
            return service;
        }

        public async Task<CapturedRequest> NextRequestAsync() {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            return await _captured.Reader.ReadAsync(cts.Token);
        }

        public async ValueTask DisposeAsync() {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
