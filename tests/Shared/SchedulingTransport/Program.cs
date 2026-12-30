using System;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Resource;
using Schemata.Core.Building;
using Schemata.Scheduling.Foundation;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Expressions.Aip;
using Schemata.Expressions.Order;
using Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;
using Schemata.Tests.SchedulingTransport;
using Schemata.Scheduling.Skeleton.Entities;

var builder = WebApplication.CreateBuilder(args);
#if SCHEDULING_HTTP || SCHEDULING_GRPC
var nestedExecutions = builder.Configuration.GetValue<bool>("NestedExecutions");
var packagedResources = builder.Configuration.GetValue<bool>("PackagedResources");
#endif

var connectionString = builder.Configuration["SqliteConnectionString"]
                    ?? $"Data Source=scheduling-{Guid.NewGuid():n};Mode=Memory;Cache=Shared;Default Timeout=30";
using var connection = new SqliteConnection(connectionString);
connection.Open();


builder.UseSchemata(schema => {
    schema.UseMapster();
#if SCHEDULING_HTTP || SCHEDULING_GRPC
    if (nestedExecutions) {
        schema.UseScheduling<SchemataJob, NestedExecution>().MapHttp().MapGrpc();
        schema.Services.AddSchemataSchedulingRepositoryStore<SchemataJob, NestedExecution>();
        ConfigureStore<NestedSchedulingDbContext, SchemataJob, NestedExecution>(schema.Services);
        schema.UseResource().UseAip().UseOrdering();
        return;
    }

    if (packagedResources) {
        var packaged = schema.UseScheduling<PackagedJob, PackagedExecution>().WithJob<SecurityProbeJob>();
#if SCHEDULING_HTTP
        packaged.MapHttp();
#else
        packaged.MapGrpc();
#endif
        schema.Services.AddSchemataSchedulingRepositoryStore<PackagedJob, PackagedExecution>();
        ConfigureStore<PackagedSchedulingDbContext, PackagedJob, PackagedExecution>(schema.Services);
        schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<PackagedExecution>, AdviceAddResourceName<PackagedExecution>>());
        schema.UseResource().UseAip().UseOrdering();
        return;
    }
#endif

    schema.Services.AddHttpContextAccessor();
    var scheduling = schema.UseScheduling().WithJob<SecurityProbeJob>();
    if (builder.Configuration.GetValue<bool>("SchedulingSecurity")) {
        schema.UseSecurity(options => options.PermissionClaimType = SchedulingAuthentication.PermissionClaim);
        schema.UseAuthentication(authentication => authentication.AddScheme<AuthenticationSchemeOptions, SchedulingAuthentication>(
            SchedulingAuthentication.SchemeName, _ => { }));
        scheduling.WithAuthentication(SchedulingAuthentication.SchemeName).WithAuthorization();

        SchedulingEntitlement<SchemataJob>.Register(schema.Services);
        SchedulingEntitlement<SchemataJobExecution>.Register(schema.Services);
    }

    var resource = schema.UseResource();
    resource.UseAip().UseOrdering();

#if SCHEDULING_HTTP || SCHEDULING_GRPC
    if (builder.Configuration.GetValue<bool>("MapBothTransports")) {
        scheduling.MapHttp().MapGrpc();
    } else {
#if SCHEDULING_HTTP
        scheduling.MapHttp();
#else
        scheduling.MapGrpc();
#endif
    }
#else
    SchedulingResourceRegistration<SchemataJob, SchemataJobExecution>.RegisterHandlers(schema.Services);
    resource.Use<SchemataJob, SchemataJob, SchemataJob, SchemataJob>(
        endpoints: [], configure: registration => registration.Methods =
            SchedulingResourceRegistration<SchemataJob, SchemataJobExecution>.JobMethods);
    resource.Use<SchemataJobExecution, Operation, Operation, Operation>(
        endpoints: [], configure: registration => {
            registration.Operations = SchedulingResourceRegistration<SchemataJob, SchemataJobExecution>.ExecutionOperations;
            registration.Methods = SchedulingResourceRegistration<SchemataJob, SchemataJobExecution>.ExecutionMethods;
        });
#endif

    schema.Services.AddSchemataSchedulingRepositoryStore();
    ConfigureStore<SchedulingDbContext, SchemataJob, SchemataJobExecution>(schema.Services);
    schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJob>, AdviceAddResourceName<SchemataJob>>());
    schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJobExecution>, AdviceAddResourceName<SchemataJobExecution>>());
});

var app = builder.Build();

if (builder.Configuration["Test:DispatchClient"] != "true") {
    using var scope = app.Services.CreateScope();
#if SCHEDULING_HTTP || SCHEDULING_GRPC
    if (nestedExecutions) {
        scope.ServiceProvider.GetRequiredService<NestedSchedulingDbContext>().Database.EnsureCreated();
    } else if (packagedResources) {
        scope.ServiceProvider.GetRequiredService<PackagedSchedulingDbContext>().Database.EnsureCreated();
    } else {
        scope.ServiceProvider.GetRequiredService<SchedulingDbContext>().Database.EnsureCreated();
    }
#else
    scope.ServiceProvider.GetRequiredService<SchedulingDbContext>().Database.EnsureCreated();
#endif
}

app.Run();

void ConfigureStore<TContext, TJob, TExecution>(IServiceCollection services)
    where TContext : DbContext where TJob : SchemataJob where TExecution : SchemataJobExecution {
    services.AddDbContextFactory<TContext>(opts => opts.UseSqlite(connectionString)
        .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
    services.AddRepository<TJob, EfCoreRepository<TContext, TJob>>();
    services.AddRepository<TExecution, EfCoreRepository<TContext, TExecution>>();
    services.AddScoped<IUnitOfWork<TContext>, EfCoreUnitOfWork<TContext>>();
}

namespace Schemata.Tests.SchedulingTransport
{
    public partial class Program;
}
