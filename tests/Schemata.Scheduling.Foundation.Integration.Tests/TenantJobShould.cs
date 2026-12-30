using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Tenancy.Foundation;
using Schemata.Tenancy.Foundation.Features;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;
using Schemata.TestFixtures;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class TenantJobShould
{
    [Fact]
    public async Task Host_Dispatch_Reads_Host_Rows_And_Tenant_Containers_Dispatch_Their_Own() {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var observed = new List<(Guid? TenantUid, Guid? Ambient, Guid? Nested)>();
        var outbound = new Mock<IRequestDispatcher>(MockBehavior.Strict);
        var services = new ServiceCollection();
        var clock = new FakeTimeProvider();
        services.AddSingleton<TimeProvider>(clock);
        services.AddDbContextFactory<TenantSchedulingDatabase>(options => options.UseSqlite(connection).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantSchedulingDatabase, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantSchedulingDatabase, SchemataTenantHost>>();
        services.AddRepository<TenantJob, EfCoreRepository<TenantSchedulingDatabase, TenantJob>>();
        services.AddRepository<TenantJobExecution, EfCoreRepository<TenantSchedulingDatabase, TenantJobExecution>>();
        var registry = new DefaultScheduledJobRegistry();
        registry.Register<ProbeJob>("probe");
        services.AddSingleton<IScheduledJobRegistry>(registry);
        services.AddSingleton(observed);
        services.AddScoped<ProbeJob>();
        services.AddScoped<IRequestHandler<NestedScopeProbe, Guid?>, NestedScopeProbeHandler>();
        services.AddSchemataScheduling<TenantJob, TenantJobExecution>();
        services.AddSchemataSchedulingRepositoryStore<TenantJob, TenantJobExecution>();
        services.AddSingleton(outbound.Object);
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseDispatch().UseRepositories(builder => {
            builder.Services.AddScoped<ProbeJob>();
            builder.Services.AddScoped<IRequestHandler<NestedScopeProbe, Guid?>, NestedScopeProbeHandler>();
            builder.Services.AddScoped<IJobExecutionStore<TenantJob, TenantJobExecution>, RepositoryJobExecutionStore<TenantJob, TenantJobExecution>>();
            builder.Services.AddScoped<JobExecutionDispatcher<TenantJob, TenantJobExecution>>();
            builder.Services.AddTransient<IRepository<TenantJob>, EfCoreRepository<TenantSchedulingDatabase, TenantJob>>();
            builder.Services.AddTransient<IRepository<TenantJobExecution>, EfCoreRepository<TenantSchedulingDatabase, TenantJobExecution>>();
            builder.Services.AddScoped<IResourceMutation<TenantJob>, ResourceMutation<TenantJob>>();
            builder.Services.AddScoped<IResourceMutation<TenantJobExecution>, ResourceMutation<TenantJobExecution>>();
        });
        await using var root = services.BuildServiceProvider();
        var tenants = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();
        var a = new SchemataTenant { Name = "a" };
        var b = new SchemataTenant { Name = "b" };
        await using (var setup = root.CreateAsyncScope()) {
            await setup.ServiceProvider.GetRequiredService<TenantSchedulingDatabase>().Database.EnsureCreatedAsync();
            var manager = setup.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
            await manager.CreateAsync(a, default);
            await manager.CreateAsync(b, default);
        }
        await using (var host = root.CreateAsyncScope()) {
            var executions = host.ServiceProvider.GetRequiredService<IRepository<TenantJobExecution>>();
            await executions.AddAsync(new() {
                Name           = "host",
                JobKey         = "probe",
                State          = ExecutionState.Pending,
                StartTime      = clock.GetUtcNow().UtcDateTime.AddMinutes(-1),
                MessageContext = new() { [TenancyConstants.Messaging.TenantIdKey] = a.Uid.ToString("D") },
            });
            await executions.CommitAsync();
        }
        foreach (var tenant in new[] { a, b }) {
            await using var scope = await tenants.CreateAsync(new(tenant.Uid));
            var executions = scope.ServiceProvider.GetRequiredService<IRepository<TenantJobExecution>>();
            await executions.AddAsync(new() {
                Name = tenant.Name, JobKey = "probe", State = ExecutionState.Pending, StartTime = clock.GetUtcNow().UtcDateTime.AddMinutes(-1),
                MessageContext = new() { [TenancyConstants.Messaging.TenantIdKey] = (tenant.Uid == a.Uid ? b.Uid : a.Uid).ToString("D") },
            });
            await executions.CommitAsync();
        }
        await root.GetRequiredService<JobExecutionDispatcher<TenantJob, TenantJobExecution>>().DispatchPendingAsync(default);
        Assert.Equal([((Guid?)null, (Guid?)null, (Guid?)null)], observed);
        await using (var verify = root.CreateAsyncScope()) {
            var database = verify.ServiceProvider.GetRequiredService<TenantSchedulingDatabase>();
            var rows = await database.Set<TenantJobExecution>().ToListAsync();
            Assert.Equal(ExecutionState.Succeeded, rows.Single(row => row.Name == "host").State);
            Assert.All(rows.Where(row => row.Name != "host"), row => Assert.Equal(ExecutionState.Pending, row.State));
        }
        foreach (var tenant in new[] { a, b }) {
            await using var scope = await tenants.CreateAsync(new(tenant.Uid));
            await scope.ServiceProvider.GetRequiredService<JobExecutionDispatcher<TenantJob, TenantJobExecution>>().DispatchPendingAsync(default);
        }
        Assert.Equal(
            new[] {
                ((Guid?)null, (Guid?)null, (Guid?)null),
                (a.Uid, (Guid?)a.Uid, (Guid?)a.Uid),
                (b.Uid, (Guid?)b.Uid, (Guid?)b.Uid),
            }.OrderBy(value => value.Item1),
            observed.OrderBy(value => value.Item1));
        await using (var verify = root.CreateAsyncScope()) {
            var database = verify.ServiceProvider.GetRequiredService<TenantSchedulingDatabase>();
            Assert.All(await database.Set<TenantJobExecution>().ToListAsync(), row => Assert.Equal(ExecutionState.Succeeded, row.State));
        }
        outbound.VerifyNoOtherCalls();
    }

    public sealed record NestedScopeProbe : ICommand<Guid?>;

    private sealed class NestedScopeProbeHandler(TenantIdentity identity) : IRequestHandler<NestedScopeProbe, Guid?>
    {
        public Task<Guid?> HandleAsync(NestedScopeProbe request, AdviceContext context, CancellationToken ct = default)
            => Task.FromResult(identity.Uid);
    }

    public sealed class ProbeJob(List<(Guid? TenantUid, Guid? Ambient, Guid? Nested)> observed, TenantIdentity identity) : IScheduledJob
    {
        public async Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
            await Task.Yield();
            var executor = parent.ServiceProvider.GetRequiredService<IRequestExecutor>();
            var nested = await executor.ExecuteAsync<NestedScopeProbe, Guid?>(new(), parent, ct);
            observed.Add((Assert.IsType<TenantJobExecution>(context.Execution).TenantUid, identity.Uid, nested));
        }
    }

}
