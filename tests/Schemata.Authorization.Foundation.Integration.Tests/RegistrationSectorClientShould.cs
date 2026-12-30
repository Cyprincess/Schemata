using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Moq.Protected;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Features;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Security.Skeleton.Entities;
using Xunit;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public class RegistrationSectorClientShould
{
    [Fact]
    public async Task Apply_The_Sector_Metadata_Through_The_Host_Client() {
        const string sector = "https://sector.example/si.json";
        const string redirect = "https://rp.example/cb";
        var services = new ServiceCollection();
        new DynamicRegistrationFeature<SchemataApplication, SchemataSecurity, SchemataToken>()
            .ConfigureServices(services, new(), new());
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
            ItExpr.Is<HttpRequestMessage>(request => request.Method == HttpMethod.Get && request.RequestUri == new Uri(sector)),
            ItExpr.IsAny<CancellationToken>()).ReturnsAsync(() => new(HttpStatusCode.OK) {
                Content = new StringContent("""["https://rp.example/cb"]"""),
            });
        HttpClient? selected = null;
        services.AddHttpClient(nameof(RegistrationMetadataMapper))
            .ConfigureHttpClient(client => {
                client.Timeout = TimeSpan.FromSeconds(42);
                selected = client;
            })
            .ConfigurePrimaryHttpMessageHandler(() => handler.Object);
        using var host = services.BuildServiceProvider();
        var options = new SchemataAuthorizationOptions();
        options.AllowedResponseTypes.Add("code");

        var app = await RegistrationMetadataMapper.ToApplicationAsync<SchemataApplication>(
            new RegisterRequest { RedirectUris = [redirect], SectorIdentifierUri = sector },
            Options.Create(options), host.GetRequiredService<IHttpClientFactory>());

        Assert.Equal(sector, app.SectorIdentifierUri);
        Assert.Equal(redirect, Assert.Single(app.RedirectUris!));
        Assert.Equal(TimeSpan.FromSeconds(42), selected?.Timeout);
    }
}
