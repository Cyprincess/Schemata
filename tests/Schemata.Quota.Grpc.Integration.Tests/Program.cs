using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using System.Security.Claims;
using Schemata.Quota.Grpc.Integration.Tests;
using Schemata.Quota.Grpc.Integration.Tests.Fixtures;
using Schemata.Quota.Skeleton;
using Schemata.Quota.Skeleton.Entities;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args });
var connectionString = builder.Configuration["SqliteConnectionString"]
                    ?? $"Data Source=quota-grpc-{Guid.NewGuid():n};Mode=Memory;Cache=Shared;Default Timeout=30";
using var connection = new SqliteConnection(connectionString);
connection.Open();

builder.Services.AddSingleton(TimeProvider.System);
if (builder.Environment.EnvironmentName != "MissingScope") {
    builder.Services.AddSingleton<IQuotaScopeResolver>(new StaticQuotaScopeResolver(new("scope")));
}
if (builder.Environment.EnvironmentName == "Unprotected") {
    builder.Services.AddSingleton<IQuotaSubjectResolver>(new AnonymousQuotaSubjectResolver());
}

builder.Services.AddDbContextFactory<QuotaTransportDbContext>(options => options.UseSqlite(connectionString)
    .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
builder.Services.AddRepository<SchemataQuotaAccount, EfCoreRepository<QuotaTransportDbContext, SchemataQuotaAccount>>();
builder.Services.AddRepository<SchemataQuotaSegment, EfCoreRepository<QuotaTransportDbContext, SchemataQuotaSegment>>();
builder.Services.AddRepository<SchemataQuotaReservation, EfCoreRepository<QuotaTransportDbContext, SchemataQuotaReservation>>();
builder.Services.AddRepository<SchemataQuotaReservationItem, EfCoreRepository<QuotaTransportDbContext, SchemataQuotaReservationItem>>();
builder.Services.AddRepository<SchemataQuotaLedgerEntry, EfCoreRepository<QuotaTransportDbContext, SchemataQuotaLedgerEntry>>();
var namedScheme = string.Equals(builder.Environment.EnvironmentName, "NamedScheme", StringComparison.Ordinal);
var standaloneGrpc = builder.Environment.EnvironmentName == "StandaloneGrpc";
builder.UseSchemata(schema => {
    schema.UseSecurity(options => options.PermissionClaimType = "permission");
    schema.UseAuthentication(
        auth => {
            auth.AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, QuotaGrpcAuthenticationHandler>(
                QuotaGrpcAuthenticationHandler.SchemeName, _ => { });
            if (namedScheme) {
                auth.AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, QuotaGrpcFallbackAuthenticationHandler>(
                    QuotaGrpcFallbackAuthenticationHandler.SchemeName, _ => { });
            }
        },
        options => {
            var defaultScheme = namedScheme ? QuotaGrpcFallbackAuthenticationHandler.SchemeName : QuotaGrpcAuthenticationHandler.SchemeName;
            options.DefaultScheme = defaultScheme;
            options.DefaultAuthenticateScheme = defaultScheme;
            options.DefaultChallengeScheme = defaultScheme;
        },
        null);
    var quota = schema.UseQuotaAccounting();
    if (standaloneGrpc) {
        schema.UseRouting();
        schema.Services.AddGrpc();
        schema.Services.AddSchemataQuotaGrpc();
    } else {
        quota.MapHttp().MapGrpc();
    }
    if (namedScheme) {
        quota.WithAuthentication(QuotaGrpcAuthenticationHandler.SchemeName).WithAuthorization();
    } else if (!string.Equals(builder.Environment.EnvironmentName, "Unprotected", StringComparison.Ordinal)) {
        quota.WithAuthentication().WithAuthorization();
    }
});

var app = builder.Build();
if (standaloneGrpc) app.MapSchemataQuotaGrpc();
if (builder.Configuration["Test:DispatchClient"] != "true") {
    using var scope = app.Services.CreateScope();
    var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<QuotaTransportDbContext>>();
    await using var database = await factory.CreateDbContextAsync();
    await database.Database.EnsureCreatedAsync();
}

app.Run();


namespace Schemata.Quota.Grpc.Integration.Tests
{
    public partial class Program;

    public sealed class QuotaTransportDbContext(DbContextOptions<QuotaTransportDbContext> options) : DbContext(options)
    {
        public DbSet<SchemataQuotaAccount> Accounts { get; set; } = null!;
        public DbSet<SchemataQuotaSegment> Segments { get; set; } = null!;
        public DbSet<SchemataQuotaReservation> Reservations { get; set; } = null!;
        public DbSet<SchemataQuotaReservationItem> ReservationItems { get; set; } = null!;
        public DbSet<SchemataQuotaLedgerEntry> Ledger { get; set; } = null!;
    }

    internal sealed class StaticQuotaScopeResolver(QuotaScope scope) : IQuotaScopeResolver
    {
        public ValueTask<QuotaScope> ResolveAsync(CancellationToken ct = default) => ValueTask.FromResult(scope);
    }

    internal sealed class AnonymousQuotaSubjectResolver : IQuotaSubjectResolver
    {
        public ValueTask<QuotaSubject> ResolveAsync(ClaimsPrincipal principal, string? requestedSubject, CancellationToken ct = default) =>
            ValueTask.FromResult(new QuotaSubject(principal.FindFirst("sub")?.Value ?? "anonymous"));
    }

    internal sealed class QuotaGrpcFallbackAuthenticationHandler(
        Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions> options,
        Microsoft.Extensions.Logging.ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder
    ) : Microsoft.AspNetCore.Authentication.AuthenticationHandler<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "Fallback";

        protected override Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.NoResult());
    }
}


