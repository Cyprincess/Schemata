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
using Schemata.Push.Http.Integration.Tests;
using Schemata.Push.Http.Integration.Tests.Fixtures;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Scheduling.Skeleton.Entities;

var builder          = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration["SqliteConnectionString"]
                    ?? $"Data Source=push-http-{Guid.NewGuid():n};Mode=Memory;Cache=Shared";
using var connection = new SqliteConnection(connectionString);
connection.Open();

builder.Services.AddDbContextFactory<PushDbContext>(options => options.UseSqlite(connectionString)
                                                                      .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
builder.Services.AddRepository<SchemataPushSubscription, EfCoreRepository<PushDbContext, SchemataPushSubscription>>();
builder.Services.AddRepository<SchemataJob, EfCoreRepository<PushDbContext, SchemataJob>>();
builder.Services.AddRepository<SchemataJobExecution, EfCoreRepository<PushDbContext, SchemataJobExecution>>();
builder.Services.AddScoped<IUnitOfWork<PushDbContext>, EfCoreUnitOfWork<PushDbContext>>();

var namedScheme = string.Equals(builder.Environment.EnvironmentName, "NamedScheme", StringComparison.Ordinal);
var jsonRegistration = builder.Configuration["Test:PushJson"];
if (jsonRegistration == "before") HttpJsonCompositionShould.ConfigureJson(builder.Services);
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
            var defaultScheme               = namedScheme ? "Fallback" : "Test";
            options.DefaultScheme             = defaultScheme;
            options.DefaultAuthenticateScheme = defaultScheme;
            options.DefaultChallengeScheme    = defaultScheme;
        },
        null);
    var push = schema.UsePush()
                     .MapHttp();
    if (namedScheme) {
        push.WithAuthentication("Test").WithAuthorization();
    } else if (!string.Equals(builder.Environment.EnvironmentName, "Unprotected", StringComparison.Ordinal)) {
        push.WithAuthentication().WithAuthorization();
    }
});

if (jsonRegistration == "after") HttpJsonCompositionShould.ConfigureJson(builder.Services);

var resourceRegistry = new ResourceRegistry();
resourceRegistry.Add(new(typeof(SchemataPushSubscription)), []);
resourceRegistry.Add(new(typeof(SchemataJob)), []);
resourceRegistry.Add(new(typeof(SchemataJobExecution)), []);
resourceRegistry.Add(new(typeof(TestSubject)), []);
builder.Services.TryAddSingleton(resourceRegistry);
builder.Services.TryAddSingleton<IResourceTypeResolver, DefaultResourceTypeResolver>();
builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<Schemata.Entity.Repository.Advisors.IRepositoryAddAdvisor<SchemataPushSubscription>, AdviceAddSubscriptionName>());

WireBindings.Register(builder.Services, "ok", "later", "partner");
builder.Services.AddKeyedSingleton<IPushTransport>("ok", new RecordingTransport("ok"));
builder.Services.AddKeyedSingleton<IPushTransport>("later", new RecordingTransport("later"));
builder.Services.AddKeyedSingleton<IPushTransport>("partner", new RecordingTransport("partner"));
builder.Services.AddKeyedSingleton<IPushTargetResolver, WebhookCustomTargets>(("ok", "webhook"));
builder.Services.AddSingleton<IPushAudiencePolicy, AllowTestBroadcast>();
builder.Services.AddKeyedSingleton<IPushControlPolicy>("ok", new StandardSendControlPolicy());
builder.Services.AddKeyedSingleton<IPushControlPolicy>("later", new StandardSendControlPolicy());
builder.Services.AddKeyedSingleton<IPushControlPolicy>("partner", new StandardSendControlPolicy(requireMerchantPermission: true));
builder.Services.AddKeyedSingleton<IPushSubscriptionControlPolicy>("fcm", new PersonalSubscriptionPolicy());
builder.Services.AddKeyedSingleton<IPushSubscriptionControlPolicy>("blocked", new PersonalSubscriptionPolicy());

var app = builder.Build();
if (builder.Configuration["Test:DispatchClient"] != "true") {
    using var scope = app.Services.CreateScope();
    await scope.ServiceProvider.GetRequiredService<PushDbContext>().Database.EnsureCreatedAsync();
    await WireBindings.EnrollAsync(scope.ServiceProvider, ["ok", "later", "partner"]);
}
app.Run();

namespace Schemata.Push.Http.Integration.Tests
{
    public partial class Program;

    internal sealed class PushFallbackAuthenticationHandler(
        Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions> options,
        Microsoft.Extensions.Logging.ILoggerFactory                                                                 logger,
        System.Text.Encodings.Web.UrlEncoder                                                                        encoder
    ) : Microsoft.AspNetCore.Authentication.AuthenticationHandler<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override System.Threading.Tasks.Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> HandleAuthenticateAsync() =>
            System.Threading.Tasks.Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.NoResult());
    }
}
