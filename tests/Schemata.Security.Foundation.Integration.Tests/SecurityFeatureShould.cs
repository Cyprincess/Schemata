using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Moq.Protected;
using Schemata.Caching.Skeleton;
using Schemata.Security.Foundation.Services;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Security.Skeleton.SecurityConstants;

namespace Schemata.Security.Foundation.Integration.Tests;

public sealed class SecurityFeatureShould
{
    [Theory]
    [InlineData(null)]
    [InlineData(Algorithms.Argon2Id)]
    public async Task Verify_Passwords_Through_The_Default_Hasher_Without_A_Specific_Registration(string? algorithm) {
        var builder = WebApplication.CreateBuilder();
        builder.UseSchemata(schema => schema.UseSecurity());
        await using var provider = builder.Services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var verifier = scope.ServiceProvider.GetRequiredService<ISecretVerifier>();
        var row = new SchemataSecurity { Kind = Kinds.Password, Algorithm = algorithm };

        row.Value = await verifier.HashAsync(row, "s3cret");
        Assert.NotEqual("s3cret", row.Value);
        Assert.True(await verifier.VerifyAsync(row, "s3cret"));
        Assert.False(await verifier.VerifyAsync(row, "wrong"));
    }

    [Fact]
    public async Task Load_Key_Material_Through_The_Host_Override_Of_The_Named_Client() {
        const string uri = "https://issuer.example/jwks";
        const string payload = """{"keys":[]}""";
        var builder = WebApplication.CreateBuilder();
        builder.UseSchemata(schema => schema.UseSecurity());
        builder.Services.AddMemoryCacheProvider();
        var clientName = SecurityKeyMaterialExtensions.HttpClientName;
        await using (var defaults = builder.Services.BuildServiceProvider()) {
            using var defaultClient = defaults.GetRequiredService<IHttpClientFactory>().CreateClient(clientName);
            Assert.Equal(TimeSpan.FromSeconds(10), defaultClient.Timeout);
        }

        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.Is<HttpRequestMessage>(request => request.RequestUri == new Uri(uri)),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
        builder.Services.AddHttpClient(clientName)
            .ConfigureHttpClient(client => client.Timeout = TimeSpan.FromSeconds(42))
            .ConfigurePrimaryHttpMessageHandler(() => handler.Object);
        await using var provider = builder.Services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        using var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(clientName);
        Assert.Equal(TimeSpan.FromSeconds(42), client.Timeout);

        var row = new SchemataSecurity { Kind = Kinds.JwksUri, CanonicalName = "securities/issuer-jwks", Value = uri };
        using var material = await row.ToKeyMaterialAsync(client, services.GetRequiredService<ICacheProvider>(),
            services.GetRequiredService<IOptions<SchemataSecurityOptions>>().Value);

        Assert.Equal(payload, Assert.IsType<SecurityKeyMaterial.JwksJson>(material?.Material).Json);
    }
}
