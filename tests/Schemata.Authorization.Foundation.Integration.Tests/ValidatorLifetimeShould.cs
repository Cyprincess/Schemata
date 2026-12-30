using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Features;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Security.Skeleton.Entities;
using Xunit;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public sealed class ValidatorLifetimeShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Authenticate_Through_The_Host_Validator_In_Each_Request_Scope(bool stateless) {
        var services = new ServiceCollection();
        services.AddOptions();
        services.AddLogging();
        var sequence = 0;
        services.AddScoped<IAccessTokenValidator<SchemataApplication, SchemataSecurity, SchemataToken>>(_ => {
            var host = new Mock<IAccessTokenValidator<SchemataApplication, SchemataSecurity, SchemataToken>>(MockBehavior.Strict);
            var subject = $"users/host-{++sequence}";
            var identity = new ClaimsIdentity([new("sub", subject)], "Bearer");
            host.Setup(validator => validator.ValidateAsync("host-token", SchemataAuthorizationSchemes.Bearer, CancellationToken.None))
                .ReturnsAsync(new ValidatedAccessToken(new(identity), "https://resource.example", "applications/host", null));
            return host.Object;
        });
        if (stateless) {
            new StatelessJwtValidationFeature<SchemataApplication, SchemataSecurity, SchemataToken>()
                .ConfigureServices(services, new(), new());
        }
        services.AddAuthorizationExecution<SchemataApplication, SchemataAuthorization, SchemataScope,
            SchemataSubjectMapping, SchemataSecurity, SchemataToken>();
        using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        Assert.Equal("users/host-1", await AuthenticateAsync(root));
        Assert.Equal("users/host-2", await AuthenticateAsync(root));
    }

    private static async Task<string?> AuthenticateAsync(ServiceProvider root) {
        using var scope = root.CreateScope();
        var services = scope.ServiceProvider;
        var handler = new SchemataAuthenticationHandler<SchemataApplication, SchemataSecurity, SchemataToken>(
            services.GetRequiredService<IOptionsMonitor<SchemataAuthenticationHandlerOptions>>(),
            services.GetRequiredService<ILoggerFactory>(), UrlEncoder.Default,
            services.GetRequiredService<IAccessTokenValidator<SchemataApplication, SchemataSecurity, SchemataToken>>(),
            services.GetRequiredService<IOptions<DPopOptions>>(),
            services.GetRequiredService<IOptions<SchemataAuthorizationOptions>>());
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Headers.Authorization = "Bearer host-token";
        await handler.InitializeAsync(new(SchemataAuthorizationSchemes.Bearer, null, handler.GetType()), http);

        var result = await handler.AuthenticateAsync();

        Assert.True(result.Succeeded, result.Failure?.Message);
        return result.Principal?.FindFirst("sub")?.Value;
    }
}
