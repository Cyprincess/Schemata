using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Resource;
using Schemata.Core.Building;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Push.Grpc.Integration.Tests;
using Schemata.Push.Grpc.Integration.Tests.Fixtures;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args });

var connectionString = $"Data Source=push-grpc-{Guid.NewGuid():n};Mode=Memory;Cache=Shared;Default Timeout=30";
using var connection = new SqliteConnection(connectionString);
connection.Open();

builder.Services.AddDbContextFactory<PushGrpcDbContext>(options => options.UseSqlite(connectionString)
    .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
builder.Services.AddRepository<SchemataPushSubscription, EfCoreRepository<PushGrpcDbContext, SchemataPushSubscription>>();
var resourceRegistry = new ResourceRegistry();
resourceRegistry.Add(new(typeof(SchemataPushSubscription)), []);
resourceRegistry.Add(new(typeof(TestSubject)), []);
builder.Services.TryAddSingleton(resourceRegistry);
builder.Services.TryAddSingleton<IResourceTypeResolver, DefaultResourceTypeResolver>();

var namedScheme = string.Equals(builder.Environment.EnvironmentName, "NamedScheme", StringComparison.Ordinal);
builder.UseSchemata(schema => {
    schema.UseSecurity(options => options.PermissionClaimType = "permission");
    schema.UseAuthentication(
        auth => {
            auth.AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, PushGrpcAuthenticationHandler>(
                "Test", _ => { });
            if (namedScheme) {
                auth.AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, PushGrpcFallbackAuthenticationHandler>(
                    "Fallback", _ => { });
            }
        },
        options => {
            var defaultScheme = namedScheme ? "Fallback" : "Test";
            options.DefaultScheme = defaultScheme;
            options.DefaultAuthenticateScheme = defaultScheme;
            options.DefaultChallengeScheme = defaultScheme;
        },
        null);
    var push = schema.UsePush().MapHttp().UseGrpc();
    if (namedScheme) {
        push.WithAuthentication("Test").WithAuthorization();
    } else if (!string.Equals(builder.Environment.EnvironmentName, "Unprotected", StringComparison.Ordinal)) {
        push.WithAuthentication().WithAuthorization();
    }
});

builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<Schemata.Entity.Repository.Advisors.IRepositoryAddAdvisor<SchemataPushSubscription>, AdviceAddSubscriptionName>());
builder.Services.AddSingleton<IPushTransport>(new RecordingTransport("ok"));
builder.Services.AddSingleton<IPushTransport>(new RecordingTransport("later"));

var app = builder.Build();

using (var scope = app.Services.CreateScope()) {
    var database = scope.ServiceProvider.GetRequiredService<PushGrpcDbContext>();
    database.Database.EnsureCreated();
}

app.Run();

namespace Schemata.Push.Grpc.Integration.Tests
{
    public partial class Program;

    internal sealed class PushGrpcFallbackAuthenticationHandler(
        Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions> options,
        Microsoft.Extensions.Logging.ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder
    ) : Microsoft.AspNetCore.Authentication.AuthenticationHandler<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override System.Threading.Tasks.Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> HandleAuthenticateAsync() =>
            System.Threading.Tasks.Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.NoResult());
    }
}

