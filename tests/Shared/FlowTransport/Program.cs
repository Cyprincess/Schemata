using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Schemata.Security.Foundation;
using Schemata.Security.Skeleton;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Core.Building;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Expressions.Aip;
using Schemata.Expressions.Order;
using Schemata.Flow.Bpmn.Extensions;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.StateMachine.Extensions;
using Schemata.Tests.FlowTransport;

var options = new WebApplicationOptions { Args = args };
var builder = WebApplication.CreateBuilder(options);

var connectionString = builder.Configuration["SqliteConnectionString"]
                    ?? $"Data Source=flow-resource-{Guid.NewGuid():n};Mode=Memory;Cache=Shared;Default Timeout=30";
using var connection = new SqliteConnection(connectionString);
connection.Open();

builder.UseSchemata(schema => {
    Schemata.Tests.Shared.FlowTestCreation.Register(schema.Services);
    var flow = schema.UseFlow().UseStateMachine().UseBpmn();
    var resource = schema.UseResource();
    resource.UseAip().UseOrdering();
    var mapping = schema.UseMapster();
#if FLOW_HTTP
    flow.MapHttp();
    mapping.Map<Student, Student>();
    resource.MapHttp().Use<Student, Student, Student, Student>();
    schema.Services.AddRepository<Student, EfCoreRepository<TestDbContext, Student>>();
    schema.Services.PostConfigure<System.Text.Json.JsonSerializerOptions>(options => options.WriteIndented = true);
#else
    flow.MapGrpc();
#endif
    if (builder.Configuration.GetValue<bool>("ParticipantSecurity")) {
        flow.WithAuthentication(ParticipantAuthentication.SchemeName).WithAuthorization();
        schema.UseAuthentication(
            authentication => authentication.AddScheme<AuthenticationSchemeOptions, ParticipantAuthentication>(ParticipantAuthentication.SchemeName, _ => { }),
            authentication => authentication.DefaultScheme = ParticipantAuthentication.SchemeName,
            null);
        schema.Services.AddScoped<IPermissionResolver, DefaultPermissionResolver>();
        schema.Services.AddScoped<IPermissionMatcher, DefaultPermissionMatcher>();
        schema.Services.Configure<SchemataSecurityOptions>(security => security.PermissionClaimType = "permission");
        schema.Services.AddScoped(typeof(IAccessProvider<,>), typeof(DefaultAccessProvider<,>));
        schema.Services.AddScoped(typeof(IEntitlementProvider<,>), typeof(DefaultEntitlementProvider<,>));
    }
    schema.Services.AddMemoryCacheProvider();

    schema.Services.AddDbContextFactory<TestDbContext>(opts => opts.UseSqlite(connectionString)
                                                                   .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
    schema.Services.AddRepository<SchemataProcess, EfCoreRepository<TestDbContext, SchemataProcess>>();
    schema.Services.AddRepository<SchemataProcessToken, EfCoreRepository<TestDbContext, SchemataProcessToken>>();
    schema.Services.AddRepository<SchemataProcessTransition, EfCoreRepository<TestDbContext, SchemataProcessTransition>>();
    schema.Services.AddRepository<SchemataProcessSource, EfCoreRepository<TestDbContext, SchemataProcessSource>>();
    schema.Services.AddRepository<SchemataProcessCompensation, EfCoreRepository<TestDbContext, SchemataProcessCompensation>>();
    schema.Services.AddRepository<SchemataProcessParticipant, EfCoreRepository<TestDbContext, SchemataProcessParticipant>>();
    schema.Services.AddScoped<IUnitOfWork<TestDbContext>, EfCoreUnitOfWork<TestDbContext>>();
});

var app = builder.Build();

if (builder.Configuration["Test:DispatchClient"] != "true") {
    using var scope = app.Services.CreateScope();
    var database = scope.ServiceProvider.GetRequiredService<TestDbContext>();
    database.Database.EnsureCreated();
}

app.Run();

namespace Schemata.Tests.FlowTransport
{
    public partial class Program;
}
