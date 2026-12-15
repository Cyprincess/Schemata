using System;
using Schemata.Push.Http.Integration.Tests;
using Schemata.Push.Http.Integration.Tests.Fixtures;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Push.Foundation;
using Schemata.Push.Http;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Core.Building;

var builder = WebApplication.CreateBuilder(args);
var connectionString = $"Data Source=push-http-{Guid.NewGuid():n};Mode=Memory;Cache=Shared";
using var connection = new SqliteConnection(connectionString);
connection.Open();

builder.Services.AddDbContextFactory<PushDbContext>(options => options.UseSqlite(connectionString)
                                                            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
builder.Services.AddRepository<SchemataPushSubscription, EfCoreRepository<PushDbContext, SchemataPushSubscription>>();
var namedScheme = string.Equals(builder.Environment.EnvironmentName, "NamedScheme", StringComparison.Ordinal);
builder.UseSchemata(schema => {
    schema.UseSecurity(options => options.PermissionClaimType = "permission");
    schema.UseAuthentication(
        auth => {
            auth.AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, PushAuthenticationHandler>("Test", _ => { });
            if (namedScheme) {
                auth.AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, PushFallbackAuthenticationHandler>("Fallback", _ => { });
            }
        },
        options => {
            var defaultScheme = namedScheme ? "Fallback" : "Test";
            options.DefaultScheme = defaultScheme;
            options.DefaultAuthenticateScheme = defaultScheme;
            options.DefaultChallengeScheme = defaultScheme;
        },
        null);
    var push = schema.UsePush().MapHttp();
    if (namedScheme) {
        push.WithAuthentication("Test").WithAuthorization();
    } else if (!string.Equals(builder.Environment.EnvironmentName, "Unprotected", StringComparison.Ordinal)) {
        push.WithAuthentication().WithAuthorization();
    }
});

var resourceRegistry = new ResourceRegistry();
resourceRegistry.Add(new(typeof(SchemataPushSubscription)), []);
resourceRegistry.Add(new(typeof(TestSubject)), []);
builder.Services.TryAddSingleton(resourceRegistry);
builder.Services.TryAddSingleton<IResourceTypeResolver, DefaultResourceTypeResolver>();
builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<Schemata.Entity.Repository.Advisors.IRepositoryAddAdvisor<SchemataPushSubscription>, AdviceAddSubscriptionName>());
builder.Services.AddSingleton<IPushTransport>(new RecordingTransport("ok"));
builder.Services.AddSingleton<IPushTransport>(new RecordingTransport("later"));

var app = builder.Build();
using (var scope = app.Services.CreateScope()) {
    scope.ServiceProvider.GetRequiredService<PushDbContext>().Database.EnsureCreated();
}
app.Run();

namespace Schemata.Push.Http.Integration.Tests
{
    public partial class Program;

    internal sealed class PushFallbackAuthenticationHandler(
        Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions> options,
        Microsoft.Extensions.Logging.ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder
    ) : Microsoft.AspNetCore.Authentication.AuthenticationHandler<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override System.Threading.Tasks.Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> HandleAuthenticateAsync() =>
            System.Threading.Tasks.Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.NoResult());
    }
}

