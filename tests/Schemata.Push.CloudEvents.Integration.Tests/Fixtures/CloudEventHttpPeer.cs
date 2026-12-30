using System;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using Schemata.Push.Foundation;

namespace Schemata.Push.CloudEvents.Tests;

internal sealed class CloudEventHttpPeer(WebApplication app, X509Certificate2 certificate) : IAsyncDisposable
{
    public Uri Address { get; } = new(app.Urls.Single());

    public static async Task<CloudEventHttpPeer> StartAsync(
        RequestDelegate receiver, HttpProtocols protocols = HttpProtocols.Http1AndHttp2
    ) {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        var now = DateTimeOffset.UtcNow;
        using var ephemeral = request.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(1));
        var certificate = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, listen => {
            listen.Protocols = protocols;
            listen.UseHttps(certificate);
        }));
        var app = builder.Build();
        try {
            app.Run(receiver);
            await app.StartAsync();
            return new CloudEventHttpPeer(app, certificate);
        } catch {
            await app.DisposeAsync();
            certificate.Dispose();
            throw;
        }
    }

    public PushHttpHandler CreateClient(Uri[] addresses, PushHttpOptions? options = null, PushDestinationPolicy? policy = null) {
        policy ??= new PushDestinationPolicy().AllowInternalDestination("127.0.0.1", Address.Port, IPAddress.Loopback);
        foreach (var address in addresses) policy.AllowDestination(address);
        options ??= new PushHttpOptions { MaxResponseBytes = 16 };
        options.RemoteCertificateValidationCallback = (_, candidate, _, _) => candidate is not null
            && string.Equals(candidate.GetCertHashString(), certificate.Thumbprint, StringComparison.OrdinalIgnoreCase);
        return PushHttpHandler.CreateHandler(policy, Options.Create(options));
    }

    public async ValueTask DisposeAsync() {
        try {
            await app.DisposeAsync();
        } finally {
            certificate.Dispose();
        }
    }
}
