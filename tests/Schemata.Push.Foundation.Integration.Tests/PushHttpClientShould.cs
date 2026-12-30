using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using Schemata.Push.Skeleton;
using Xunit;

namespace Schemata.Push.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class PushHttpClientShould
{
    [Fact]
    public async Task Deny_Unregistered_Destination_Before_Any_Connection() {
        var receivedBodies = new ConcurrentQueue<byte[]>();
        var policy         = new PushDestinationPolicy {
            Connector = (_, _, _) => throw new InvalidOperationException("Connection must never be attempted."),
        };
        using var handler = PushHttpHandler.CreateHandler(policy);
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://hooks.example.test/payment") {
            Content = new ByteArrayContent([1, 2, 3]),
        };

        await Assert.ThrowsAsync<PushDestinationDeniedException>(() => client.SendAsync(request, CancellationToken.None));
        Assert.Empty(receivedBodies);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("10.0.0.5")]
    [InlineData("172.16.4.2")]
    [InlineData("192.168.1.20")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("fe80::1")]
    [InlineData("fc00::1")]
    [InlineData("fd00:ec2::254")]
    public async Task Deny_Restricted_Addresses_And_Mixed_Dns_Responses_At_Connect_Revalidation(string forbiddenIp) {
        var connected = false;
        var uri       = new Uri("https://hooks.example.test/events");
        var policy    = new PushDestinationPolicy()
            .AllowDestination(uri);
        policy.AddressResolver = (_, _) => ValueTask.FromResult(new[] {
            IPAddress.Parse("93.184.216.34"), // Public IP paired with restricted IP -> mixed DNS must deny!
            IPAddress.Parse(forbiddenIp),
        });
        policy.Connector = (_, _, _) => {
            connected = true;
            throw new InvalidOperationException("Connector must never run for restricted IPs.");
        };

        using var handler  = PushHttpHandler.CreateHandler(policy);
        using var client   = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Post, uri) {
            Content = new ByteArrayContent([1, 2, 3]),
        };

        await Assert.ThrowsAsync<PushDestinationDeniedException>(() => client.SendAsync(request, CancellationToken.None));
        Assert.False(connected);
    }

    [Fact]
    public async Task Enforce_Dns_Rebinding_Rejection_When_Address_Changes_From_Public_To_Loopback() {
        var call   = 0;
        var uri    = new Uri("https://rebind.example.test/hook");
        var policy = new PushDestinationPolicy().AllowDestination(uri);
        policy.AddressResolver = (_, _) => ValueTask.FromResult(new[] {
            ++call == 1 ? IPAddress.Parse("93.184.216.34") : IPAddress.Loopback,
        });
        var connectedIps = new List<IPAddress>();
        policy.Connector = (_, ip, _) => {
            connectedIps.Add(ip);
            throw new IOException("simulated remote close on public ip");
        };

        using var handler = PushHttpHandler.CreateHandler(policy);
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

        // First call resolves public IP -> passes policy and invokes connector with that exact IP.
        using (var first = new HttpRequestMessage(HttpMethod.Post, uri)) {
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.SendAsync(first, CancellationToken.None));
        }
        Assert.Equal([IPAddress.Parse("93.184.216.34")], connectedIps);

        // Second call rebinds to loopback -> denied BEFORE connector runs!
        using (var second = new HttpRequestMessage(HttpMethod.Post, uri)) {
            await Assert.ThrowsAsync<PushDestinationDeniedException>(() => client.SendAsync(second, CancellationToken.None));
        }
        Assert.Single(connectedIps);
    }

    [Fact]
    public async Task Reject_Plaintext_UserInfo_Fragment_And_Host_Override() {
        var uri    = new Uri("https://hooks.example.test/payment");
        var policy = new PushDestinationPolicy().AllowDestination(uri);
        using var handler = PushHttpHandler.CreateHandler(policy);
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

        using (var httpReq = new HttpRequestMessage(HttpMethod.Post, "http://hooks.example.test/payment")) {
            await Assert.ThrowsAsync<PushDestinationDeniedException>(() => client.SendAsync(httpReq, CancellationToken.None));
        }

        using (var userInfo = new HttpRequestMessage(HttpMethod.Post, "https://user:pass@hooks.example.test/payment")) {
            await Assert.ThrowsAsync<PushDestinationDeniedException>(() => client.SendAsync(userInfo, CancellationToken.None));
        }

        using (var fragment = new HttpRequestMessage(HttpMethod.Post, "https://hooks.example.test/payment#frag")) {
            await Assert.ThrowsAsync<PushDestinationDeniedException>(() => client.SendAsync(fragment, CancellationToken.None));
        }

        using (var hostOverride = new HttpRequestMessage(HttpMethod.Post, uri)) {
            hostOverride.Headers.Host = "evil.example.test";
            await Assert.ThrowsAsync<PushDestinationDeniedException>(() => client.SendAsync(hostOverride, CancellationToken.None));
        }
    }

    [Fact]
    public async Task Enforce_Strict_Post_Only_Appended_Access_Token_Authorization_Without_Leaking_Token() {
        await using var server = await IsolatedHttpsServer.StartAsync(async ctx => {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync("ok");
        });

        var baseUri   = new Uri($"{server.Origin}/events?tenant=acme");
        var plainUri  = new Uri($"{server.Origin}/plain");
        var policy    = new PushDestinationPolicy()
            .AllowInternalDestination("127.0.0.1", server.Port, IPAddress.Loopback)
            .AllowDestination(baseUri, allowAppendedAccessToken: true)
            .AllowDestination(plainUri, allowAppendedAccessToken: false);

        // Original URI already carrying access_token must be rejected at registration.
        Assert.Throws<ArgumentException>(() =>
            policy.AllowDestination(new Uri($"{server.Origin}/bad?access_token=existing"), allowAppendedAccessToken: true));

        using var handler = PushHttpHandler.CreateHandler(policy, Options.Create(new PushHttpOptions {
            RemoteCertificateValidationCallback = (_, cert, _, _) => server.MatchesCert(cert),
        }));
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

        // Allowed POST appending exactly one access_token after original query.
        using (var allowed = new HttpRequestMessage(HttpMethod.Post, $"{server.Origin}/events?tenant=acme&access_token=tok_secret_123") {
            Content = new ByteArrayContent([1, 2, 3]),
        }) {
            using var resp = await client.SendAsync(allowed, CancellationToken.None);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
        Assert.Equal(1, server.RequestCount);

        // Disallowed variants must fail BEFORE connection and NEVER leak the token in exception messages.
        var deniedCases = new (HttpMethod Method, string Url)[] {
            (HttpMethod.Options, $"{server.Origin}/events?tenant=acme&access_token=tok_secret_123"),
            (HttpMethod.Get,     $"{server.Origin}/events?tenant=acme&access_token=tok_secret_123"),
            (HttpMethod.Post,    $"{server.Origin}/events?access_token=tok_secret_123"),
            (HttpMethod.Post,    $"{server.Origin}/events?tenant=other&access_token=tok_secret_123"),
            (HttpMethod.Post,    $"{server.Origin}/events?tenant=acme&access_token=tok_1&access_token=tok_2"),
            (HttpMethod.Post,    $"{server.Origin}/events?tenant=acme&access_token=tok_secret_123&extra=1"),
            (HttpMethod.Post,    $"{server.Origin}/events?tenant=acme&access%5Ftoken=tok_secret_123"),
            (HttpMethod.Post,    $"{server.Origin}/events?tenant=acme&access_token="),
            (HttpMethod.Post,    $"{server.Origin}/plain?access_token=tok_secret_123"),
        };

        foreach (var (method, url) in deniedCases) {
            using var req = new HttpRequestMessage(method, url) { Content = new ByteArrayContent([9]) };
            var error     = await Assert.ThrowsAsync<PushDestinationDeniedException>(() => client.SendAsync(req, CancellationToken.None));
            Assert.DoesNotContain("tok_secret_123", error.Message);
            Assert.DoesNotContain(server.Origin, error.Message);
        }
        Assert.Equal(1, server.RequestCount);
    }

    [Fact]
    public async Task Do_Not_Follow_Redirects_Verify_Certificates_By_Default_And_Recheck_After_Revocation_On_Pooled_Connection() {
        await using var secondServer = await IsolatedHttpsServer.StartAsync(async ctx => {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync("second");
        });

        await using var firstServer = await IsolatedHttpsServer.StartAsync(ctx => {
            if (ctx.Request.Path == "/redirect") {
                ctx.Response.StatusCode       = StatusCodes.Status302Found;
                ctx.Response.Headers.Location = $"{secondServer.Origin}/stolen";
                return Task.CompletedTask;
            }

            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return ctx.Response.WriteAsync("first");
        });

        var redirectUri = new Uri($"{firstServer.Origin}/redirect");
        var okUri       = new Uri($"{firstServer.Origin}/ok");
        var policy      = new PushDestinationPolicy()
            .AllowInternalDestination("127.0.0.1", firstServer.Port, IPAddress.Loopback)
            .AllowDestination(redirectUri)
            .AllowDestination(okUri);

        // 1. Default TLS validation rejects self-signed certificate.
        using (var strictHandler = PushHttpHandler.CreateHandler(policy))
        using (var strictClient = new HttpClient(strictHandler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan })
        using (var req = new HttpRequestMessage(HttpMethod.Post, okUri)) {
            await Assert.ThrowsAsync<HttpRequestException>(() => strictClient.SendAsync(req, CancellationToken.None));
        }

        // 2. Approved isolated cert: redirect is NOT followed, second server receives ZERO bodies/headers.
        using var handler = PushHttpHandler.CreateHandler(policy, Options.Create(new PushHttpOptions {
            RemoteCertificateValidationCallback = (_, cert, _, _) => firstServer.MatchesCert(cert),
        }));
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using (var redirReq = new HttpRequestMessage(HttpMethod.Post, redirectUri) {
            Content = new ByteArrayContent("secret-body"u8.ToArray()),
        }) {
            redirReq.Headers.TryAddWithoutValidation("Authorization", "Bearer top-secret");
            using var resp = await client.SendAsync(redirReq, CancellationToken.None);
            Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        }
        Assert.Equal(0, secondServer.RequestCount);

        // 3. Open pooled connection on okUri, then revoke destination -> next request denied without touching server!
        using (var firstOk = new HttpRequestMessage(HttpMethod.Post, okUri)) {
            using var resp = await client.SendAsync(firstOk, CancellationToken.None);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
        var countBeforeRevoke = firstServer.RequestCount;
        Assert.True(policy.RemoveDestination(okUri));

        using (var revokedReq = new HttpRequestMessage(HttpMethod.Post, okUri)) {
            await Assert.ThrowsAsync<PushDestinationDeniedException>(() => client.SendAsync(revokedReq, CancellationToken.None));
        }
        Assert.Equal(countBeforeRevoke, firstServer.RequestCount);
    }

    [Theory]
    [InlineData(32, 32)]
    [InlineData(int.MaxValue, 3)]
    public async Task Send_The_Exact_Body_With_A_Valid_Request_Limit(int limit, int length) {
        await using var server = await IsolatedHttpsServer.StartAsync(ctx => ctx.Request.Body.CopyToAsync(ctx.Response.Body));
        var uri = new Uri($"{server.Origin}/echo");
        var policy = new PushDestinationPolicy()
            .AllowInternalDestination("127.0.0.1", server.Port, IPAddress.Loopback)
            .AllowDestination(uri);
        using var handler = PushHttpHandler.CreateHandler(policy, Options.Create(new PushHttpOptions {
            MaxRequestBytes = limit,
            RemoteCertificateValidationCallback = (_, cert, _, _) => server.MatchesCert(cert),
        }));
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

        var payload = Enumerable.Range(1, length).Select(i => (byte)i).ToArray();
        using var request = new HttpRequestMessage(HttpMethod.Post, uri) {
            Content = new UnknownLengthStreamContent(payload),
        };
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(payload, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(1, server.RequestCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Block_An_Expired_Delivery_Before_Any_Http_Send(bool expiresBeforeBuffering) {
        var now = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider { Now = now };
        var expiresAt = expiresBeforeBuffering ? now : now.AddSeconds(1);
        var wasRead = false;
        using var content = new AdvancingStream(() => {
            wasRead = true;
            clock.Now = expiresAt;
        });
        await using var server = await IsolatedHttpsServer.StartAsync(ctx => ctx.Response.WriteAsync("late"));
        var uri = new Uri($"{server.Origin}/delivery");
        var policy = new PushDestinationPolicy()
            .AllowInternalDestination("127.0.0.1", server.Port, IPAddress.Loopback)
            .AllowDestination(uri);
        using var handler = PushHttpHandler.CreateHandler(policy, Options.Create(new PushHttpOptions {
            RemoteCertificateValidationCallback = (_, cert, _, _) => server.MatchesCert(cert),
        }));
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new StreamContent(content) };
        request.Options.Set(PushHttpHandler.Deadline, new PushHttpDeadline(expiresAt, clock));

        var error = await Assert.ThrowsAsync<PushDestinationDeniedException>(
            () => client.SendAsync(request));

        Assert.Equal("ttl_elapsed", error.Reason);
        Assert.Equal(!expiresBeforeBuffering, wasRead);
        Assert.Equal(0, server.RequestCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Preserve_Only_Observed_Http_Evidence_When_A_Tls_Response_Is_Interrupted(bool sendHeaders, bool stall) {
        using var cert = CreateLoopbackCertificate();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var uri = new Uri($"https://127.0.0.1:{port}/delivery");
        var policy = new PushDestinationPolicy()
            .AllowInternalDestination("127.0.0.1", port, IPAddress.Loopback)
            .AllowDestination(uri);
        var options = new PushHttpOptions {
            RemoteCertificateValidationCallback = (_, candidate, _, _) => MatchesCertificate(cert, candidate),
        };
        if (stall) options.Timeout = TimeSpan.FromSeconds(2);
        using var handler = PushHttpHandler.CreateHandler(policy, Options.Create(options));
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = ReplyAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, uri) {
            Content = new StringContent("payload"),
        };
        try {
            if (!sendHeaders) {
                if (stall) {
                    var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SendAsync(request, guard.Token));
                    Assert.False(guard.IsCancellationRequested);
                    Assert.Null(PushHttpHandler.FindResponseBody(canceled));
                } else {
                    await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(request, guard.Token));
                }
                return;
            }

            var error = await Assert.ThrowsAsync<PushResponseBodyException>(() => client.SendAsync(request, guard.Token));
            Assert.Equal(PushResponseBodyFailure.Interrupted, error.Failure);
            using var headers = error.CreateHeaderResponse();
            Assert.Equal(HttpStatusCode.TooManyRequests, headers.StatusCode);
            Assert.Equal("00019", Assert.Single(headers.Headers.NonValidated["Retry-After"]));
            Assert.Equal(["first", "second"], headers.Headers.NonValidated["Verification-Evidence"].ToArray());
            Assert.Equal("text/plain", Assert.Single(headers.Content.Headers.NonValidated["Content-Type"]));
        } finally {
            release.TrySetResult();
            await server;
        }

        async Task ReplyAsync() {
            using var peer = await listener.AcceptTcpClientAsync(guard.Token);
            await using var tls = new SslStream(peer.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions {
                ServerCertificate = cert,
                ApplicationProtocols = [SslApplicationProtocol.Http11],
            }, guard.Token);
            using var reader = new StreamReader(tls, leaveOpen: true);
            Assert.Equal("POST /delivery HTTP/1.1", await reader.ReadLineAsync(guard.Token));
            while (await reader.ReadLineAsync(guard.Token) is { Length: > 0 }) { }
            var body = new char[7];
            Assert.Equal(body.Length, await reader.ReadBlockAsync(body.AsMemory(), guard.Token));
            Assert.Equal("payload", new string(body));

            if (sendHeaders) {
                await tls.WriteAsync(
                    "HTTP/1.1 429 Too Many Requests\r\nRetry-After: 00019\r\nVerification-Evidence: first\r\nVerification-Evidence: second\r\nContent-Type: text/plain\r\nContent-Length: 64\r\nConnection: close\r\n\r\npartial"u8.ToArray(),
                    guard.Token);
            }
            if (stall) {
                await release.Task.WaitAsync(guard.Token);
            } else {
                await tls.ShutdownAsync().WaitAsync(guard.Token);
            }
        }
    }

    [Fact]
    public async Task Cancel_After_Receiving_Headers_With_The_Original_Token_And_Evidence() {
        const int bodySize = 1024 * 1024;
        var bodyProgress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await IsolatedHttpsServer.StartAsync(async ctx => {
            ctx.Response.StatusCode = StatusCodes.Status410Gone;
            ctx.Response.Headers.Location = "/messages/17";
            ctx.Response.ContentLength = bodySize;
            // Writing past the initial HTTP/2 window requires the client to consume body bytes.
            await ctx.Response.Body.WriteAsync(new byte[bodySize / 2], ctx.RequestAborted);
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            bodyProgress.TrySetResult();
            await release.Task.WaitAsync(ctx.RequestAborted);
        }, HttpProtocols.Http2);
        var uri = new Uri($"{server.Origin}/delivery");
        var policy = new PushDestinationPolicy()
            .AllowInternalDestination("127.0.0.1", server.Port, IPAddress.Loopback)
            .AllowDestination(uri);
        using var handler = PushHttpHandler.CreateHandler(policy, Options.Create(new PushHttpOptions {
            RemoteCertificateValidationCallback = (_, cert, _, _) => server.MatchesCert(cert),
        }));
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using var caller = new CancellationTokenSource();
        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        var sending = client.SendAsync(request, caller.Token);
        try {
            await bodyProgress.Task.WaitAsync(TimeSpan.FromSeconds(5));
            caller.Cancel();

            var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
            Assert.Equal(caller.Token, canceled.CancellationToken);
            var evidence = Assert.IsType<PushResponseBodyException>(PushHttpHandler.FindResponseBody(canceled));
            Assert.Equal(PushResponseBodyFailure.Interrupted, evidence.Failure);
            using var headers = evidence.CreateHeaderResponse();
            Assert.Equal(HttpStatusCode.Gone, headers.StatusCode);
            Assert.Equal("/messages/17", headers.Headers.Location?.OriginalString);
            Assert.Equal(1, server.RequestCount);
        } finally {
            caller.Cancel();
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task Enforce_Request_Response_And_Concurrency_Limits() {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await IsolatedHttpsServer.StartAsync(async ctx => {
            switch (ctx.Request.Path.Value) {
                case "/exact":
                    ctx.Response.ContentLength = 64;
                    await ctx.Response.Body.WriteAsync(new byte[64]);
                    break;
                case "/oversize-resp":
                case "/streaming-resp":
                    ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    ctx.Response.Headers.RetryAfter = "00023";
                    ctx.Response.Headers.Location = "/messages/17";
                    ctx.Response.Headers.Append("Verification-Evidence", "first");
                    ctx.Response.Headers.Append("Verification-Evidence", "second");
                    if (ctx.Request.Path == "/oversize-resp") {
                        ctx.Response.ContentLength = 65;
                    }
                    await ctx.Response.StartAsync();
                    await ctx.Response.Body.WriteAsync(new byte[65]);
                    break;
                case "/disconnect":
                    ctx.Abort();
                    break;
                case "/slow":
                    entered.TrySetResult();
                    await gate.Task.WaitAsync(ctx.RequestAborted);
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    break;
                default:
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    await ctx.Response.WriteAsync("ok");
                    break;
            }
        });

        var okUri       = new Uri($"{server.Origin}/ok");
        var oversizeUri = new Uri($"{server.Origin}/oversize-resp");
        var slowUri     = new Uri($"{server.Origin}/slow");
        var policy      = new PushDestinationPolicy()
            .AllowInternalDestination("127.0.0.1", server.Port, IPAddress.Loopback)
            .AllowDestination(okUri)
            .AllowDestination(oversizeUri)
            .AllowDestination(new Uri($"{server.Origin}/exact"))
            .AllowDestination(new Uri($"{server.Origin}/streaming-resp"))
            .AllowDestination(new Uri($"{server.Origin}/disconnect"))
            .AllowDestination(slowUri);

        using var handler = PushHttpHandler.CreateHandler(policy, Options.Create(new PushHttpOptions {
            MaxRequestBytes                     = 32,
            MaxResponseBytes                    = 64,
            MaxConcurrentRequests               = 1,
            ConcurrencyAcquireTimeout           = TimeSpan.Zero,
            RemoteCertificateValidationCallback = (_, cert, _, _) => server.MatchesCert(cert),
        }));
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

        // Oversized request (both known-length and unknown-length stream) denied BEFORE sending.
        using (var bigKnown = new HttpRequestMessage(HttpMethod.Post, okUri) { Content = new ByteArrayContent(new byte[33]) }) {
            var err = await Assert.ThrowsAsync<PushDestinationDeniedException>(() => client.SendAsync(bigKnown, CancellationToken.None));
            Assert.Equal("request_too_large", err.Reason);
        }
        using (var bigStream = new HttpRequestMessage(HttpMethod.Post, okUri) { Content = new UnknownLengthStreamContent(new byte[33]) }) {
            var err = await Assert.ThrowsAsync<PushDestinationDeniedException>(() => client.SendAsync(bigStream, CancellationToken.None));
            Assert.Equal("request_too_large", err.Reason);
        }
        Assert.Equal(0, server.RequestCount);

        using (var exact = new HttpRequestMessage(HttpMethod.Post, $"{server.Origin}/exact"))
        using (var response = await client.SendAsync(exact, CancellationToken.None)) {
            Assert.Equal(64, (await response.Content.ReadAsByteArrayAsync()).Length);
        }

        foreach (var uri in new[] { oversizeUri, new Uri($"{server.Origin}/streaming-resp") }) {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri);
            var err = await Assert.ThrowsAsync<PushResponseBodyException>(() => client.SendAsync(request, CancellationToken.None));
            Assert.Equal(PushResponseBodyFailure.TooLarge, err.Failure);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, err.StatusCode);
            using (var headers = err.CreateHeaderResponse()) {
                Assert.Equal("00023", Assert.Single(headers.Headers.NonValidated["Retry-After"]));
                Assert.Equal(TimeSpan.FromSeconds(23), headers.Headers.RetryAfter?.Delta);
                Assert.Equal("/messages/17", headers.Headers.Location?.OriginalString);
                Assert.Equal(["first", "second"], headers.Headers.GetValues("Verification-Evidence"));
            }
            using var reread = err.CreateHeaderResponse();
            Assert.Equal(TimeSpan.FromSeconds(23), reread.Headers.RetryAfter?.Delta);
        }

        using (var disconnect = new HttpRequestMessage(HttpMethod.Post, $"{server.Origin}/disconnect")) {
            await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(disconnect, CancellationToken.None));
        }
        using (var recovery = new HttpRequestMessage(HttpMethod.Post, okUri))
        using (var response = await client.SendAsync(recovery, CancellationToken.None)) {
            Assert.Equal("ok", await response.Content.ReadAsStringAsync());
        }

        using var slowReq = new HttpRequestMessage(HttpMethod.Post, slowUri);
        var inFlight      = client.SendAsync(slowReq, CancellationToken.None);
        try {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var saturatedReq = new HttpRequestMessage(HttpMethod.Post, okUri);
            var err = await Assert.ThrowsAsync<PushDestinationDeniedException>(() => client.SendAsync(saturatedReq, CancellationToken.None));
            Assert.Equal("concurrency_limit_exceeded", err.Reason);
        } finally {
            gate.TrySetResult();
        }

        using var completed = await inFlight;
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Final_Async_Preparation_Does_Not_Bypass_Deadline_Or_Revoked_Egress(bool elapsed) {
        await using var server = await IsolatedHttpsServer.StartAsync(ctx => ctx.Response.WriteAsync("unexpected"));
        var uri = new Uri($"{server.Origin}/target");
        var policy = new PushDestinationPolicy()
            .AllowInternalDestination(uri.Host, uri.Port, IPAddress.Loopback).AllowDestination(uri);
        using var handler = PushHttpHandler.CreateHandler(policy, Options.Create(new PushHttpOptions {
            RemoteCertificateValidationCallback = (_, cert, _, _) => server.MatchesCert(cert),
        }));
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        var clock = new FixedTimeProvider();
        var expires = clock.GetUtcNow().AddSeconds(3);
        using var post = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new StringContent("body") };
        post.Options.Set(PushHttpHandler.Deadline, new PushHttpDeadline(expires, clock, async (message, remaining, token) => {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            Assert.Equal(TimeSpan.FromSeconds(3), remaining);
            Assert.Equal("body", await message.Content!.ReadAsStringAsync(token));
            if (elapsed) clock.Now = expires;
            else policy.RemoveDestination(uri);
        }));
        var error = await Assert.ThrowsAsync<PushDestinationDeniedException>(() => client.SendAsync(post));
        Assert.Equal(elapsed ? PushConstants.TtlElapsed : "destination_denied", error.Reason);
        Assert.Equal(0, server.RequestCount);
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class AdvancingStream(Action onRead) : MemoryStream([1, 2, 3])
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
            onRead();
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    private static X509Certificate2 CreateLoopbackCertificate() {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
    }

    private static bool MatchesCertificate(X509Certificate2 expected, X509Certificate? candidate) =>
        candidate is not null && string.Equals(candidate.GetCertHashString(), expected.Thumbprint, StringComparison.OrdinalIgnoreCase);

    private sealed class UnknownLengthStreamContent(byte[] data) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(data, 0, data.Length);
        protected override bool TryComputeLength(out long length) {
            length = -1;
            return false;
        }
    }

    internal sealed class IsolatedHttpsServer : IAsyncDisposable
    {
        private readonly WebApplication  _app;
        private readonly X509Certificate2 _cert;
        private int _count;

        public string Origin       { get; }
        public int    Port         { get; }
        public int    RequestCount => Volatile.Read(ref _count);

        private IsolatedHttpsServer(WebApplication app, X509Certificate2 cert, Uri address) {
            _app   = app;
            _cert  = cert;
            Origin = address.GetLeftPart(UriPartial.Authority);
            Port   = address.Port;
        }

        public bool MatchesCert(X509Certificate? candidate) => MatchesCertificate(_cert, candidate);

        public static async Task<IsolatedHttpsServer> StartAsync(RequestDelegate handler, HttpProtocols protocols = HttpProtocols.Http1AndHttp2) {
            var cert = CreateLoopbackCertificate();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => {
                l.Protocols = protocols;
                l.UseHttps(cert);
            }));
            var app = builder.Build();
            IsolatedHttpsServer? holder = null;
            app.Run(async ctx => {
                if (holder is not null) {
                    Interlocked.Increment(ref holder._count);
                }

                await handler(ctx);
            });
            await app.StartAsync();
            var uri = new Uri(app.Urls.Single());
            holder  = new(app, cert, uri);
            return holder;
        }

        public async ValueTask DisposeAsync() {
            await _app.StopAsync();
            await _app.DisposeAsync();
            _cert.Dispose();
        }
    }
}
