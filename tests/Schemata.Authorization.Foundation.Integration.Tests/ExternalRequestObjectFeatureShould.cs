using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Moq.Protected;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Features;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Caching.Skeleton;
using Schemata.Core;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public sealed class ExternalRequestObjectFeatureShould
{
    [Theory]
    [InlineData("http", false, false)]
    [InlineData("https", false, true)]
    [InlineData("http", true, true)]
    public async Task Apply_Default_Bounds_And_Honor_Host_Overrides(string scheme, bool configured, bool sends) {
        var uri = new Uri($"{scheme}://rp.example/request");
        var payload = new string('x', 128 * 1024);
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
               .Setup<Task<HttpResponseMessage>>("SendAsync",
                  ItExpr.Is<HttpRequestMessage>(request => request.RequestUri == uri), ItExpr.IsAny<CancellationToken>())
               .ReturnsAsync(() => Response(payload));
        using var host = BuildHost(handler, configured ? options => {
            options.AllowHttpUris = true;
            options.MaximumResponseBytes = null;
        } : null);
        using var scope = host.CreateScope();
        var resolver = scope.ServiceProvider.GetRequiredService<IExternalRequestObjectResolver>();
        var app = Application([uri.OriginalString]);

        if (configured) {
            Assert.Equal(payload, await resolver.ResolveAsync(app, uri, CancellationToken.None));
        } else {
            var error = await Assert.ThrowsAsync<OAuthException>(() => resolver.ResolveAsync(app, uri, CancellationToken.None));
            Assert.Equal(OAuthErrors.InvalidRequestUri, error.Status);
        }
        handler.Protected().Verify("SendAsync", Times.Exactly(sends ? 1 : 0), ItExpr.Is<HttpRequestMessage>(request => request.RequestUri == uri),
            ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_A_Stalled_Retrieval_At_The_Configured_Timeout(bool stallBody) {
        var uri = new Uri("https://rp.example/request");
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
               .Setup<Task<HttpResponseMessage>>("SendAsync",
                   ItExpr.Is<HttpRequestMessage>(request => request.RequestUri == uri), ItExpr.IsAny<CancellationToken>())
               .Returns(async (HttpRequestMessage _, CancellationToken ct) => {
                   if (!stallBody) {
                       await WaitForCancellation(ct);
                   }

                   var body = new Mock<Stream>();
                   body.Setup(stream => stream.ReadAsync(It.IsAny<Memory<byte>>(), It.IsAny<CancellationToken>()))
                       .Returns(async (Memory<byte> _, CancellationToken bodyToken) => {
                           await WaitForCancellation(bodyToken);
                           return 0;
                       });
                   return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body.Object) };
               });
        using var host = BuildHost(handler, options => options.Timeout = TimeSpan.FromMilliseconds(250));
        using var scope = host.CreateScope();
        var resolver = scope.ServiceProvider.GetRequiredService<IExternalRequestObjectResolver>();
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var resolved = resolver.ResolveAsync(Application([uri.OriginalString]), uri, cleanup.Token);
        try {
            var retrievalToken = await entered.Task.WaitAsync(cleanup.Token);
            var error = await Assert.ThrowsAsync<OAuthException>(() => resolved.WaitAsync(cleanup.Token));

            Assert.Equal(OAuthErrors.InvalidRequestUri, error.Status);
            Assert.True(retrievalToken.IsCancellationRequested);
            Assert.False(cleanup.IsCancellationRequested);
            handler.Protected().Verify("SendAsync", Times.Once(),
                ItExpr.Is<HttpRequestMessage>(request => request.RequestUri == uri), ItExpr.IsAny<CancellationToken>());
        } finally {
            await cleanup.CancelAsync();
        }

        async Task WaitForCancellation(CancellationToken ct) {
            entered.SetResult(ct);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
    }

    [Fact]
    public async Task Honor_Longer_Host_Http_Client_Timeout_End_To_End() {
        var sent = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
               .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
               .Returns((HttpRequestMessage _, CancellationToken ct) => {
                   sent.SetResult(ct);
                   return reply.Task.WaitAsync(ct);
               });
        using var host = BuildHost(handler, options => options.Timeout = TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5));
        using var scope = host.CreateScope();
        var resolver = scope.ServiceProvider.GetRequiredService<IExternalRequestObjectResolver>();
        var uri = new Uri("https://rp.example/request");
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var resolved = resolver.ResolveAsync(Application([uri.OriginalString]), uri, cleanup.Token);
        try {
            var requestToken = await sent.Task.WaitAsync(cleanup.Token);
            // The request has entered the handler; keep it unfinished beyond the feature's shorter timeout.
            await Task.Delay(TimeSpan.FromMilliseconds(150), cleanup.Token);
            Assert.False(requestToken.IsCancellationRequested);
            reply.SetResult(Response("signed-object"));
            Assert.Equal("signed-object", await resolved);
        } finally {
            await cleanup.CancelAsync();
        }
    }

    private static ServiceProvider BuildHost(Mock<HttpMessageHandler> handler,
        Action<ExternalRequestObjectOptions>? configure = null, TimeSpan? timeout = null) {
        var services = new ServiceCollection();
        var configurators = new Configurators();
        if (configure is not null) configurators.Set(configure);
        new ExternalRequestObjectsFeature().ConfigureServices(services, new(), configurators);
        var cache = new Mock<ICacheProvider>();
        cache.Setup(value => value.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((byte[]?)null);
        cache.Setup(value => value.SetAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
            It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        services.AddSingleton(cache.Object);
        var clients = services.AddHttpClient(ExternalRequestObjectResolver.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => handler.Object);
        if (timeout is { } value) clients.ConfigureHttpClient(client => client.Timeout = value);
        return services.BuildServiceProvider();
    }

    private static HttpResponseMessage Response(string body) {
        return new(HttpStatusCode.OK) {
            Content = new StringContent(body, Encoding.UTF8, "application/oauth-authz-req+jwt"),
        };
    }

    private static SchemataApplication Application(ICollection<string> uris) {
        return new() {
            ClientId = "external-client",
            Timestamp = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            RequestUris = uris,
        };
    }

}
