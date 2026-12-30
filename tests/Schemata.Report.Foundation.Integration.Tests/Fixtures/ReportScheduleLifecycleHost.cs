using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Core;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Insight.Foundation.Drivers;
using Schemata.Report.Testing;
using Schemata.Report.Skeleton.Entities;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Report.Foundation.Integration.Tests.Fixtures;

internal sealed class ReportScheduleLifecycleHost(WebApplication app, string? ownedPath) : IAsyncDisposable
{
    public IServiceProvider Services => app.Services;

    public ScheduleMutationControl Control => Services.GetRequiredService<ScheduleMutationControl>();

    public static Task<ReportScheduleLifecycleHost> CreateAsync(
        bool configured = false, Action<IServiceCollection>? configure = null, string? databasePath = null, bool installScheduler = true,
        Action<SchemataBuilder>? configureReport = null, bool installReportBridge = true
    ) => CreateAsync<ScheduleReport>(configured, configure, databasePath, installScheduler, configureReport, installReportBridge);

    public static async Task<ReportScheduleLifecycleHost> CreateAsync<TReport>(
        bool configured = false, Action<IServiceCollection>? configure = null, string? databasePath = null, bool installScheduler = true,
        Action<SchemataBuilder>? configureReport = null, bool installReportBridge = true
    ) where TReport : SchemataReport, new() {
        var path = databasePath ?? Path.Combine(Path.GetTempPath(), $"report-schedule-{Guid.NewGuid():n}.db");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions {
            ApplicationName = typeof(ReportScheduleLifecycleHost).Assembly.GetName().Name,
            Args = ["--urls", "http://127.0.0.1:0"],
        });
        builder.Services.AddSingleton<IStartupFilter, ScheduleRoutingStartup>();
        builder.UseSchemata(schema => {
            schema.Services.AddDbContextFactory<ScheduleDbContext>(options => options
                .UseSqlite($"Data Source={path};Pooling=False")
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            schema.Services.AddRepository<TReport, EfCoreRepository<ScheduleDbContext, TReport>>();
            schema.Services.AddRepository<SchemataReportSnapshot, EfCoreRepository<ScheduleDbContext, SchemataReportSnapshot>>();
            schema.Services.AddRepository<SchemataReportSnapshotChunk, EfCoreRepository<ScheduleDbContext, SchemataReportSnapshotChunk>>();
            schema.Services.AddSingleton<ScheduleMutationControl>();
            schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<ScheduleReport>, BlockReportCreate>());
            schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryUpdateAdvisor<ScheduleReport>, BlockReportUpdate>());
            if (installScheduler) {
                schema.Services.AddRepository<SchemataJob, EfCoreRepository<ScheduleDbContext, SchemataJob>>();
                schema.Services.AddRepository<SchemataJobExecution, EfCoreRepository<ScheduleDbContext, SchemataJobExecution>>();
                schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJob>, AdviceAddResourceName<SchemataJob>>());
                schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJobExecution>, AdviceAddResourceName<SchemataJobExecution>>());
                schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJob>, RejectJobWrite>());
                schema.Services.AddSchemataSchedulingRepositoryStore();
                schema.UseScheduling();
            }
            schema.Services.AddScoped<IUnitOfWork<ScheduleDbContext>, EfCoreUnitOfWork<ScheduleDbContext>>();
            var reports = schema.UseReport<TReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>();
            if (configured) {
                schema.Services.AddRepository<SourceRecord, EfCoreRepository<ScheduleDbContext, SourceRecord>>();
                schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataReportSnapshot>, AdviceAddResourceName<SchemataReportSnapshot>>());
                schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataReportSnapshotChunk>, AdviceAddResourceName<SchemataReportSnapshotChunk>>());
                schema.UseInsight(insight => insight
                    .AddRepositorySource<SourceRecord, SourceQuery>("configuration-source", record => new SourceQuery { Value = record.Value })
                    .AddSourceDriver<RepositoryDriver>(RepositoryDriver.DriverName));
                reports.Define("configured", definition => definition.From("configuration-source", "c").Periodic(interval: TimeSpan.FromDays(1)));
                reports.Define("manual-configured", definition => definition.From("configuration-source", "c"));
            }
            if (installReportBridge) {
                reports.UseScheduling();
                schema.UseReport<TReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>().UseScheduling();
            }
            configureReport?.Invoke(schema);
        });
        if (installScheduler) {
            ReportTestResources.AddResourceTypeResolver(builder.Services, typeof(SchemataJob), typeof(SchemataJobExecution));
        }
        configure?.Invoke(builder.Services);
        var app = builder.Build();
        var host = new ReportScheduleLifecycleHost(app, databasePath is null ? path : null);
        try {
            await using (var scope = app.Services.CreateAsyncScope()) {
                var db = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
                if (await db.Database.EnsureCreatedAsync() && configured) {
                    db.Add(new SourceRecord { Uid = Guid.NewGuid(), Name = "configured-row", Value = 7 });
                    await db.SaveChangesAsync();
                }
            }
            await app.StartAsync();
            return host;
        } catch {
            await host.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync() {
        try {
            await app.StopAsync();
        } finally {
            await app.DisposeAsync();
            if (ownedPath is not null) File.Delete(ownedPath);
        }
    }
}

internal sealed class ReportClock(DateTimeOffset start) : TimeProvider
{
    private long _utcTicks = start.UtcTicks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

    public void SetUtcNow(DateTime value) => Interlocked.Exchange(ref _utcTicks, value.Ticks);
}

internal sealed class ScheduleRoutingStartup : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) {
        return app => {
            app.UseRouting();
            next(app);
        };
    }
}

[CanonicalName("reports/{report}")]
public sealed class ScheduleReport : SchemataReport, ISoftDelete
{
    public DateTime? DeleteTime { get; set; }

    public DateTime? PurgeTime { get; set; }
}

public sealed class ScheduleDbContext(DbContextOptions<ScheduleDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder builder) {
        builder.Entity<SourceRecord>().HasKey(row => row.Uid);
        builder.Entity<SchemataReport>(entity => {
            entity.HasKey(report => report.Uid);
            entity.OwnsOne(report => report.Retention);
        });
        builder.Entity<ScheduleReport>(entity => {
            entity.HasBaseType((Type?)null);
            entity.HasKey(report => report.Uid);
            entity.OwnsOne(report => report.Retention);
        });
        builder.Entity<SchemataReportSnapshot>().HasKey(snapshot => snapshot.Uid);
        builder.Entity<SchemataReportSnapshotChunk>().HasKey(chunk => chunk.Uid);
        builder.Entity<SchemataJob>(entity => {
            entity.HasKey(job => job.Uid);
            entity.Property(job => job.JobKey).UseCollation("NOCASE");
        });
        builder.Entity<SchemataJobExecution>().HasKey(execution => execution.Uid);
    }
}

internal sealed class ScheduleMutationControl
{
    public bool BlockCreate { get; set; }

    public bool BlockUpdate { get; set; }

    public string? RejectedPrefix { get; set; }
}

internal sealed class BlockReportCreate(ScheduleMutationControl control) : IRepositoryAddAdvisor<ScheduleReport>
{
    public int Order => int.MaxValue;

    public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<ScheduleReport> repository, ScheduleReport entity, MutationOptions options, CancellationToken ct) {
        return Task.FromResult(control.BlockCreate ? AdviseResult.Block : AdviseResult.Continue);
    }
}

internal sealed class BlockReportUpdate(ScheduleMutationControl control) : IRepositoryUpdateAdvisor<ScheduleReport>
{
    public int Order => int.MaxValue;

    public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<ScheduleReport> repository, ScheduleReport entity, MutationOptions options, CancellationToken ct) {
        return Task.FromResult(control.BlockUpdate ? AdviseResult.Block : AdviseResult.Continue);
    }
}

internal sealed class RejectJobWrite(ScheduleMutationControl control) : IRepositoryAddAdvisor<SchemataJob>
{
    public int Order => int.MaxValue;

    public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataJob> repository, SchemataJob entity, MutationOptions options, CancellationToken ct) {
        if (control.RejectedPrefix is { } prefix && entity.Key?.StartsWith(prefix, StringComparison.Ordinal) == true) {
            throw new InvalidOperationException($"Job write rejected: {entity.Key}");
        }
        return Task.FromResult(AdviseResult.Continue);
    }
}
