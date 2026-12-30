using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Core.Building;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Expressions.Aip;
using Schemata.Expressions.Order;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Resource.Grpc.Integration.Tests.Fixtures;
using Schemata.Resource.Integration.Tests.Fixtures;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Tests.ResourceTransport;

var options = new WebApplicationOptions { Args = args };

var builder = WebApplication.CreateBuilder(options);
var connectionString = builder.Configuration["SqliteConnectionString"]
                    ?? $"Data Source=resource-grpc-{Guid.NewGuid():n};Mode=Memory;Cache=Shared;Default Timeout=30";
using var connection = new SqliteConnection(connectionString);
connection.Open();

builder.UseSchemata(schema => {
    schema.UseMapster().Map<Student, Student>();
    schema.UseMapster().Map<Trash, Trash>();
    schema.UseMapster().Map<LockedStudent, LockedStudent>();
    schema.UseMapster().Map<IdempotentOrderRequest, IdempotentOrder>();
    schema.UseScheduling().MapGrpc();
    schema.UseFlow().MapGrpc();

    var resource = schema.UseResource();
    resource.UseAip().UseOrdering();
    if (builder.Configuration["ResourceSnapshot"] == "true") {
        resource.MapGrpc();
        var endpoints = new[] { GrpcResourceAttribute.Name };
        ResourceAttribute? input = null;
        resource.Use<Student, Student, Student, Student>(endpoints, registration => input = registration);
        var operations = builder.Configuration["ResourceSnapshotEmpty"] == "true"
            ? Array.Empty<Operations>() : new[] { Operations.Create, Operations.List, Operations.Get };
        schema.UseResource().Use<Student, Student, Student, Student>(endpoints, registration => {
            registration.AuthenticationScheme = "SnapshotScheme";
            registration.DefaultPageSize = 2;
            registration.MaxPageSize = 3;
            registration.TotalSize = TotalSizeMode.None;
            registration.Operations = operations;
        });
        endpoints[0] = "Disabled";
        if (operations.Length > 0) operations[0] = Operations.Delete;
        input!.Endpoints = ["Disabled"];
        input.AuthenticationScheme = "MutatedScheme";
        input.DefaultPageSize = 99;
        input.MaxPageSize = 99;
        input.Operations = [];
        schema.Services.AddSingleton(input);
    } else if (builder.Configuration["ForeignMethod"] == "true") {
        resource.MapHttp().MapGrpc().Use<Student, Student, Student, Student>(null, registration =>
            registration.Methods = [new("returnRecord", typeof(ReturnRecordHandler<TestDbContext, Student>))]);
    } else {
        resource.MapGrpc().Use<Student, Student, Student, Student>(null, registration => {
            if (builder.Configuration["FreshnessPreview"] == "true") {
                registration.Methods = [
                    new("preview", typeof(PreviewHandler<Student>)) { Method = ResourceHttpMethod.Get },
                ];
            }
        });
    }
    resource.MapGrpc().Use<Trash, Trash, Trash, Trash>();
    resource.MapGrpc().Use<LockedStudent, LockedStudent, LockedStudent, LockedStudent>();
    resource.MapGrpc().Use<IdempotentOrder, IdempotentOrderRequest, IdempotentOrder, IdempotentOrder>();
    if (builder.Configuration["GrpcResourceDeclaration"] == "true") {
        resource.MapHttp().MapGrpc().AddResource<HttpNote>();
        resource.AddResource<GrpcNote>();
        schema.UseMapster().Map<HttpNote, HttpNote>().Map<GrpcNote, GrpcNote>();
        schema.Services.AddRepository<HttpNote, EfCoreRepository<TestDbContext, HttpNote>>();
        schema.Services.AddRepository<GrpcNote, EfCoreRepository<TestDbContext, GrpcNote>>();
        schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<HttpNote>, AdviceAddResourceName<HttpNote>>());
        schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<GrpcNote>, AdviceAddResourceName<GrpcNote>>());
    }
    var parentActions = builder.Configuration["ParentActions"];
    if (builder.Configuration["ParentPreview"] == "true" || builder.Configuration["ForeignMethod"] == "true" || parentActions is not null) {
        schema.UseMapster().Map<ParentedRecordRequest, ParentedRecord>().Map<ParentedRecord, ParentedRecord>();
        resource.MapGrpc().Use<ParentedRecord, ParentedRecordRequest, ParentedRecord, ParentedRecord>(null, registration => {
            if (parentActions is null) return;
            registration.AuthenticationScheme = TestAuthHandler.TestAuthScheme;
            registration.Methods = ParentedRecordActions.Methods<TestDbContext>(parentActions == "reverse");
        });
        if (parentActions is not null) {
            resource.WithAuthorization<ParentedRecord>();
            ParentedRecordActions.AddPolicy(schema.Services);
        }
        schema.Services.AddParentedRecordCreateAccess();
        schema.Services.AddRepository<ParentedRecord, EfCoreRepository<TestDbContext, ParentedRecord>>();
        schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<ParentedRecord>, AdviceAddResourceName<ParentedRecord>>());
    }

    // Disable validation so freshness behavior remains isolated.
    resource.WithoutCreateValidation().WithoutUpdateValidation();
    if (builder.Configuration["WithoutFreshness"] == "true" || builder.Configuration["ForeignMethod"] == "true") {
        resource.WithoutFreshness();
    }

    schema.UseAuthentication(auth => auth.AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.TestAuthScheme, null));
    schema.UseAuthentication(auth => auth.AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, TestAuthHandler>("SnapshotScheme", null));

    schema.Services.AddMemoryCacheProvider();
    schema.Services.AddSchemataSchedulingRepositoryStore();

    schema.Services.AddDbContextFactory<TestDbContext>(opts => opts.UseSqlite(connectionString)
                                                                   .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());

    schema.Services.AddRepository<Student, EfCoreRepository<TestDbContext, Student>>();
    schema.Services.AddRepository<Trash, EfCoreRepository<TestDbContext, Trash>>();
    schema.Services.AddRepository<LockedStudent, EfCoreRepository<TestDbContext, LockedStudent>>();
    schema.Services.AddRepository<SchemataJob, EfCoreRepository<TestDbContext, SchemataJob>>();
    schema.Services.AddRepository<SchemataProcess, EfCoreRepository<TestDbContext, SchemataProcess>>();
    schema.Services.AddRepository<SchemataProcessToken, EfCoreRepository<TestDbContext, SchemataProcessToken>>();
    schema.Services.AddRepository<SchemataProcessTransition, EfCoreRepository<TestDbContext, SchemataProcessTransition>>();
    schema.Services.AddRepository<SchemataProcessSource, EfCoreRepository<TestDbContext, SchemataProcessSource>>();
    schema.Services.AddRepository<SchemataProcessCompensation, EfCoreRepository<TestDbContext, SchemataProcessCompensation>>();
    schema.Services.AddRepository<SchemataJobExecution, EfCoreRepository<TestDbContext, SchemataJobExecution>>();
    schema.Services.AddScoped<IUnitOfWork<TestDbContext>, EfCoreUnitOfWork<TestDbContext>>();
    schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<Trash>, AdviceAddTrashName>());
    schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<Trash>, AdviceNoWriteTrash>());
    schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryUpdateAdvisor<Trash>, AdviceNoWriteTrash>());

    // Supply the leaf name before canonical-name advice builds students/{slug}.
    schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IResourceCreateAdvisor<Student, Student, Student>, AdviceAddStudentName>());
    schema.Services.AddRepository<IdempotentOrder, EfCoreRepository<TestDbContext, IdempotentOrder>>();
    schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<IdempotentOrder>, AdviceAddResourceName<IdempotentOrder>>());
    schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJob>, AdviceAddResourceName<SchemataJob>>());
    schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJobExecution>, AdviceAddResourceName<SchemataJobExecution>>());
    schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataProcess>, AdviceAddResourceName<SchemataProcess>>());
    schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataProcessToken>, AdviceAddResourceName<SchemataProcessToken>>());
    schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataProcessTransition>, AdviceAddResourceName<SchemataProcessTransition>>());
    schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataProcessCompensation>, AdviceAddResourceName<SchemataProcessCompensation>>());

    var tenancy = schema.UseTenancy<TestTenantManager, SchemataTenant, SchemataTenantHost>().UseDispatch();
    tenancy.Services.TryAddEnumerable(ServiceDescriptor.Scoped<ITenantResolver, TestTenantResolver>());
    tenancy.UseState(state => state.CookiePrefix = "g.");
    var registry = ResourceRegistry.GetOrAdd(schema.Options, schema.Services);
    tenancy.ForTenant((_, tenant, _) => {
        foreach (var resource in registry.Resources) {
            tenant.AddResourceExecution(resource);
        }
    });
});

var app = builder.Build();

if (builder.Configuration["Test:DispatchClient"] != "true") {
    using var scope = app.Services.CreateScope();
    var database = scope.ServiceProvider.GetRequiredService<TestDbContext>();
    database.Database.EnsureCreated();
}

app.Run();

namespace Schemata.Resource.Grpc.Integration.Tests
{
    public partial class Program;
}
