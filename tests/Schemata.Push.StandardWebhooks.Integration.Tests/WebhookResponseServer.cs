using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Push.Foundation;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Advisors;
using Xunit;

namespace Schemata.Push.StandardWebhooks.Integration.Tests;

internal sealed class WebhookResponseServer(WebApplication app, X509Certificate2 certificate) : IAsyncDisposable
{
    public Uri Address { get; } = new(app.Urls.Single());

    public static async Task<WebhookResponseServer> StartAsync(RequestDelegate reply) {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        var certificate = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => {
            l.Protocols = HttpProtocols.Http1;
            l.UseHttps(certificate);
        }));
        var app = builder.Build();
        app.Run(reply);
        await app.StartAsync();
        return new WebhookResponseServer(app, certificate);
    }

    public PushHttpHandler CreateClient(TimeSpan acquireTimeout = default, params string[] paths) => CreateClient(1, acquireTimeout, paths);

    public PushHttpHandler CreateClient(int concurrency, TimeSpan acquireTimeout, params string[] paths) {
        var policy = new PushDestinationPolicy()
            .AllowInternalDestination("127.0.0.1", Address.Port, IPAddress.Loopback)
            .AllowDestination(Address);
        foreach (var path in paths) policy.AllowDestination(new Uri(Address, path));
        return PushHttpHandler.CreateHandler(policy, Options.Create(new PushHttpOptions {
            MaxResponseBytes = 16,
            MaxConcurrentRequests = concurrency,
            ConcurrencyAcquireTimeout = acquireTimeout,
            RemoteCertificateValidationCallback = (_, candidate, _, _) => candidate is not null
                && string.Equals(candidate.GetCertHashString(), certificate.Thumbprint, StringComparison.OrdinalIgnoreCase),
        }));
    }

    public static async Task WriteUnavailableBodyAsync(HttpContext context, string body) {
        if (body == "interrupted") {
            await context.Request.Body.CopyToAsync(Stream.Null, context.RequestAborted);
            context.Response.ContentLength = 16;
            await context.Response.Body.WriteAsync(new byte[1]);
            await context.Response.Body.FlushAsync();
            return;
        }

        if (body == "declared") context.Response.ContentLength = 17;
        await context.Response.StartAsync();
        await context.Response.Body.WriteAsync(new byte[17]);
    }

    public async ValueTask DisposeAsync() {
        await app.DisposeAsync();
        certificate.Dispose();
    }
}
