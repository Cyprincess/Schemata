using System;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Expressions.Aip;
using Schemata.Expressions.Order;
using Schemata.Scheduling.Integration.Tests.Fixtures;
using Schemata.Scheduling.Skeleton.Entities;

var builder = WebApplication.CreateBuilder(args);
var nestedExecutions = builder.Configuration.GetValue<bool>("NestedExecutions");

var connectionString = $"Data Source=scheduling-http-{Guid.NewGuid():n};Mode=Memory;Cache=Shared;Default Timeout=30";
using var connection = new SqliteConnection(connectionString);
connection.Open();

builder.UseSchemata(schema => {
    schema.UseMapster();
    if (nestedExecutions) {
        schema.UseScheduling<SchemataJob, NestedExecution>().MapHttp().MapGrpc();
        schema.Services.AddSchemataSchedulingRepositoryStore<SchemataJob, NestedExecution>();
        schema.Services.AddDbContextFactory<NestedSchedulingDbContext>(opts => opts.UseSqlite(connectionString)
            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        schema.Services.AddRepository<SchemataJob, EfCoreRepository<NestedSchedulingDbContext, SchemataJob>>();
        schema.Services.AddRepository<NestedExecution, EfCoreRepository<NestedSchedulingDbContext, NestedExecution>>();
        schema.Services.AddScoped<IUnitOfWork<NestedSchedulingDbContext>, EfCoreUnitOfWork<NestedSchedulingDbContext>>();
        schema.UseResource().UseAip().UseOrdering();
        return;
    }

    var scheduling = schema.UseScheduling();
    if (builder.Configuration.GetValue<bool>("SchedulingSecurity")) {
        schema.UseSecurity(options => options.PermissionClaimType = SchedulingAuthentication.PermissionClaim);
        schema.UseAuthentication(authentication => authentication.AddScheme<AuthenticationSchemeOptions, SchedulingAuthentication>(
            SchedulingAuthentication.SchemeName, _ => { }));
        scheduling.WithAuthentication(SchedulingAuthentication.SchemeName).WithAuthorization().WithJob<SecurityProbeJob>();

        SchedulingEntitlement<SchemataJob>.Register(schema.Services);
        SchedulingEntitlement<SchemataJobExecution>.Register(schema.Services);
    }

    scheduling.MapHttp().MapGrpc();

    var resource = schema.UseResource();
    resource.UseAip().UseOrdering();

    schema.Services.AddSchemataSchedulingRepositoryStore();
    schema.Services.AddDbContextFactory<SchedulingDbContext>(opts => opts.UseSqlite(connectionString)
                                                                       .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
    schema.Services.AddRepository<SchemataJob, EfCoreRepository<SchedulingDbContext, SchemataJob>>();
    schema.Services.AddRepository<SchemataJobExecution, EfCoreRepository<SchedulingDbContext, SchemataJobExecution>>();
    schema.Services.AddScoped<IUnitOfWork<SchedulingDbContext>, EfCoreUnitOfWork<SchedulingDbContext>>();
    schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJob>, AdviceAddResourceName<SchemataJob>>());
    schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJobExecution>, AdviceAddResourceName<SchemataJobExecution>>());
});

var app = builder.Build();

using (var scope = app.Services.CreateScope()) {
    if (nestedExecutions) {
        scope.ServiceProvider.GetRequiredService<NestedSchedulingDbContext>().Database.EnsureCreated();
    } else {
        scope.ServiceProvider.GetRequiredService<SchedulingDbContext>().Database.EnsureCreated();
    }
}

app.Run();

namespace Schemata.Scheduling.Integration.Tests
{
    public partial class Program;
}
