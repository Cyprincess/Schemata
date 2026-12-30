using System;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Core;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository.Advisors;
using Schemata.Expressions.Aip;
using Schemata.Expressions.Order;
using Schemata.Insight.Foundation.Drivers;
using Schemata.Report.Foundation;
using Schemata.Report.Testing;
using Schemata.Report.Skeleton.Entities;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Report.Http.Integration.Tests;

internal sealed class ReportHttpHost(WebApplication app, SqliteConnection connection) : IAsyncDisposable
{
    public WebApplication App { get; } = app;

    public static async Task<ReportHttpHost> StartAsync(
        Action<SchemataBuilder, SchemataReportBuilder<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>? configure = null
    ) {
        var connection = new SqliteConnection($"Data Source=report-http-{Guid.NewGuid():n};Mode=Memory;Cache=Shared");
        WebApplication? app = null;
        try {
            await connection.OpenAsync();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
            builder.WebHost.UseTestServer();
            builder.Services.AddSchemataJsonSerializer(json => {
                var resolver = new DefaultJsonTypeInfoResolver();
                resolver.Modifiers.Add(info => {
                    if (info.Type == typeof(SchemataReport)) {
                        info.Properties.Single(property => property.Name == "definition").Name = "hostDefinition";
                    }
                });
                json.TypeInfoResolver = resolver;
            });
            builder.Services.AddDbContextFactory<ReportDatabase>(options => options.UseSqlite(connection.ConnectionString)
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            builder.Services.AddRepository<SourceRecord, EfCoreRepository<ReportDatabase, SourceRecord>>();
            builder.Services.AddRepository<SchemataReport, EfCoreRepository<ReportDatabase, SchemataReport>>();
            builder.Services.AddRepository<SchemataReportSnapshot, EfCoreRepository<ReportDatabase, SchemataReportSnapshot>>();
            builder.Services.AddRepository<SchemataReportSnapshotChunk, EfCoreRepository<ReportDatabase, SchemataReportSnapshotChunk>>();
            builder.Services.AddRepository<SchemataJob, EfCoreRepository<ReportDatabase, SchemataJob>>();
            builder.Services.AddRepository<SchemataJobExecution, EfCoreRepository<ReportDatabase, SchemataJobExecution>>();
            builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataReport>, AdviceAddReportName>());
            builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataReportSnapshot>, AdviceAddResourceName<SchemataReportSnapshot>>());
            builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataReportSnapshotChunk>, AdviceAddResourceName<SchemataReportSnapshotChunk>>());
            builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJob>, AdviceAddResourceName<SchemataJob>>());
            builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJobExecution>, AdviceAddResourceName<SchemataJobExecution>>());
            builder.Services.Configure<SchemataSchedulingOptions>(options => options.OperationPollInterval = TimeSpan.FromMilliseconds(10));
            builder.Services.AddMemoryCacheProvider();
            builder.Services.AddSchemataSchedulingRepositoryStore();

            builder.UseSchemata(schema => {
                var mapper = schema.UseMapster();
                mapper.Map<SchemataReport, SchemataReport>();
                mapper.Map<SchemataReportSnapshot, SchemataReportSnapshot>();
                schema.UseInsight(insight => {
                    insight.UseAip().UseOrdering();
                    insight.AddRepositorySource<SourceRecord, SourceQuery>("source-records", row => new SourceQuery { Value = row.Value, Secret = row.Value });
                    insight.AddSourceDriver<RepositoryDriver>(RepositoryDriver.DriverName);
                });
                schema.UseScheduling().MapHttp();
                var reports = schema.UseReport();
                reports.Define("dsl-records", definition => definition.From("source-records", "record").Select("value"));
                configure?.Invoke(schema, reports);
                reports.MapHttp().UseScheduling();
            });
            app = builder.Build();
            await using (var scope = app.Services.CreateAsyncScope()) {
                var database = scope.ServiceProvider.GetRequiredService<ReportDatabase>();
                await database.Database.EnsureCreatedAsync();
                for (var value = 1; value <= 3; value++) {
                    database.Add(new SourceRecord { Uid = new Guid(value, 0, 0, new byte[8]), Name = $"record-{value}", Value = value });
                }
                await database.SaveChangesAsync();
            }
            await app.StartAsync();
            return new(app, connection);
        } catch {
            try {
                if (app is not null) await app.DisposeAsync();
            } finally {
                await connection.DisposeAsync();
            }
            throw;
        }
    }

    public async ValueTask DisposeAsync() {
        try {
            await App.DisposeAsync();
        } finally {
            await connection.DisposeAsync();
        }
    }

    private sealed class ReportDatabase(DbContextOptions<ReportDatabase> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) {
            model.Entity<SourceRecord>();
            model.Entity<SchemataReport>().OwnsOne(report => report.Retention);
            model.Entity<SchemataReportSnapshot>();
            model.Entity<SchemataReportSnapshotChunk>();
            model.Entity<SchemataJob>();
            model.Entity<SchemataJobExecution>();
        }
    }
}
