using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Core.Features;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Common;
using Schemata.Messaging.Skeleton;
using Schemata.Push.Scheduling;
using Schemata.Push.Foundation.Features;
using Schemata.Push.Scheduling.Commands;
using Schemata.Push.Scheduling.Features;
using Schemata.Push.Scheduling.Handlers;
using Schemata.Push.Scheduling.Runtime;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Push.Tests;

public class ScheduledPushServiceShould
{
    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData(null)]
    [InlineData("reports/daily")]
    public async Task Scheduled_Send_Persists_Only_Explicit_Subject(string? subject) {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContextFactory<ScheduleDbContext>(options => options.UseSqlite(connection)
            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataJob, EfCoreRepository<ScheduleDbContext, SchemataJob>>();
        services.AddRepository<SchemataJobExecution, EfCoreRepository<ScheduleDbContext, SchemataJobExecution>>();
        services.AddScoped<IUnitOfWork<ScheduleDbContext>, EfCoreUnitOfWork<ScheduleDbContext>>();
        var registry = new ResourceRegistry();
        registry.Add(new ResourceAttribute<SchemataJob>(), []);
        registry.Add(new ResourceAttribute<SchemataJobExecution>(), []);
        services.AddSingleton(registry);
        services.AddSingleton<IResourceTypeResolver, DefaultResourceTypeResolver>();
        var names = new Mock<IRepositoryAddAdvisor<SchemataJobExecution>>();
        names.Setup(value => value.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<IRepository<SchemataJobExecution>>(),
                It.IsAny<SchemataJobExecution>(), It.IsAny<MutationOptions>(), It.IsAny<CancellationToken>()))
            .Callback<AdviceContext, IRepository<SchemataJobExecution>, SchemataJobExecution, MutationOptions, CancellationToken>(
                (_, _, row, _, _) => row.Name = "consumer-send")
            .ReturnsAsync(AdviseResult.Continue);
        services.AddSingleton(names.Object);
        services.AddSchemataJsonSerializer(_ => { });
        services.AddSchemataScheduling();
        services.AddSchemataSchedulingRepositoryStore();
        services.AddSchemataPush();
        services.AddSingleton<IRequestHandler<SchedulePushRequest, PushSubmissionResult>, SchedulePushHandler>();
        await using var provider = services.BuildServiceProvider();
        using (var scope = provider.CreateScope())
            await scope.ServiceProvider.GetRequiredService<ScheduleDbContext>().Database.EnsureCreatedAsync();
        var scheduler = provider.GetRequiredService<DefaultScheduler<SchemataJob, SchemataJobExecution>>();
        provider.GetRequiredService<IScheduledJobRegistry>().Register<PushDispatchJob>("push.dispatch");
        await scheduler.StartAsync(CancellationToken.None);
        try {
            var context = new PushContext(new { Subject = "reports/payload" }, new TopicTarget("tenants/acme")) {
                Subject = subject, Metadata = new System.Collections.Generic.Dictionary<string, string?> { ["subject"] = "reports/metadata" },
            };
            var service = new ScheduledPushService(provider.GetRequiredService<IRequestDispatcher>());
            var submission = await service.ScheduleSendAsync(context, DateTimeOffset.UtcNow.AddDays(1), CancellationToken.None);
            var operation = Assert.IsType<Operation>(submission.Operation);
            Assert.Empty(submission.Results);
            Assert.Equal(subject, operation.Metadata?.Subject);
            using var scope = provider.CreateScope();
            var rows = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
            var row = await rows.FirstOrDefaultAsync(query => query.Where(value => value.CanonicalName == operation.CanonicalName), CancellationToken.None);
            Assert.NotNull(row);
            Assert.Null(row.Job);
            Assert.Equal(subject, row.Subject);
            Assert.Equal(subject, OperationMapper.FromExecution(row).Metadata?.Subject);
        } finally {
            await scheduler.StopAsync(CancellationToken.None);
        }
    }

    public sealed class ScheduleDbContext(DbContextOptions<ScheduleDbContext> options) : DbContext(options)
    {
        public DbSet<SchemataJob> Jobs => Set<SchemataJob>();
        public DbSet<SchemataJobExecution> Executions => Set<SchemataJobExecution>();
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task ScheduleSendAsync_CapturesTriggerArgs_And_ReturnsMatchingOperation()
    {
        JobContext? staged = null;
        CancellationToken capturedToken = default;
        var uid         = Guid.NewGuid();
        var scheduledAt = DateTimeOffset.Parse("2025-01-15T09:30:00+02:00");
        var context     = new PushContext("payload", new TopicTarget("alerts")) { Subject = "reports/daily" };
        using var cts   = new CancellationTokenSource();
        var execution = new SchemataJobExecution {
            Uid          = uid,
            CanonicalName = $"operations/{uid:n}",
            Method       = "send",
            State        = ExecutionState.Pending,
        };

        var scheduler = new Mock<IScheduler>();
        scheduler.Setup(s => s.TriggerAsync<PushDispatchJob>(
                It.IsAny<JobContext>(),
                It.IsAny<CancellationToken>()))
            .Callback((JobContext ctx, CancellationToken token) => {
                staged       = ctx;
                capturedToken = token;
            })
            .ReturnsAsync(execution);

        using var services = BuildServices(scheduler.Object);
        var service = new ScheduledPushService(services.GetRequiredService<IRequestDispatcher>());

        var submission = await service.ScheduleSendAsync(context, scheduledAt, cts.Token);
        var operation = Assert.IsType<Operation>(submission.Operation);
        Assert.Empty(submission.Results);

        Assert.NotNull(staged);

        Assert.NotNull(staged.ArgsJson);
        var roundTrip = JsonSerializer.Deserialize<PushContext>(staged.ArgsJson, SchemataJson.Default);
        Assert.NotNull(roundTrip);
        Assert.Equal("payload", Assert.IsType<string>(roundTrip.Message));
        Assert.Equal("alerts", Assert.IsType<TopicTarget>(roundTrip.Target).Topic);
        Assert.Equal("reports/daily", staged.Subject);
        Assert.Equal("reports/daily", roundTrip.Subject);
        Assert.Equal(cts.Token, capturedToken);

        Assert.Equal("send", staged.Method);

        Assert.NotNull(staged.ExecutionUid);
        Assert.NotEqual(Guid.Empty, staged.ExecutionUid.Value);

        Assert.NotNull(staged.StartTime);
        Assert.Equal(DateTimeKind.Utc, staged.StartTime.Value.Kind);
        Assert.Equal(scheduledAt.UtcDateTime, staged.StartTime.Value);


        Assert.Equal(execution.CanonicalName, operation.CanonicalName);
        Assert.False(operation.Done);
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task ScheduleSendAsync_Without_Time_Leaves_StartTime_Null() {
        JobContext? staged = null;
        var scheduler = new Mock<IScheduler>();
        scheduler.Setup(value => value.TriggerAsync<PushDispatchJob>(
                            It.IsAny<JobContext>(), It.IsAny<CancellationToken>()))
                 .Callback((JobContext context, CancellationToken _) => staged = context)
                 .ReturnsAsync(new SchemataJobExecution {
                     Uid           = Guid.NewGuid(),
                     CanonicalName = $"operations/{Guid.NewGuid():n}",
                     State         = ExecutionState.Pending,
                 });
        using var services = BuildServices(scheduler.Object);
        var service = new ScheduledPushService(services.GetRequiredService<IRequestDispatcher>());

        await service.ScheduleSendAsync(
            new("payload", new TopicTarget("alerts")),
            null,
            CancellationToken.None);

        Assert.NotNull(staged);
        Assert.Null(staged.StartTime);
        Assert.Null(staged.Subject);
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public void UseScheduling_Declares_Generic_Push_Feature_Dependency() {
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UsePush<CustomSubscription>().UseScheduling();

        Assert.True(builder.HasFeature<SchemataPushFeature<CustomSubscription>>());
        Assert.True(builder.HasFeature<SchemataPushFeature>());
        Assert.True(builder.HasFeature<SchemataPushSchedulingFeature>());

        var dependsOn = typeof(SchemataPushSchedulingFeature)
            .GetCustomAttributes(typeof(DependsOnAttribute), false)
            .Cast<DependsOnAttribute>()
            .Select(attribute => attribute.Type)
            .ToArray();
        Assert.Contains(typeof(SchemataPushFeature<>), dependsOn);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Layer", "Integration")]
    public async Task Missing_Scheduler_Dispatches_Once_And_Returns_Actual_Outcomes(bool future) {
        var transport = new Mock<IPushTransport>();
        transport.SetupGet(value => value.Name).Returns("observed");
        var accepted = TransportResult.Sent("observed", provider: "receipt");
        transport.Setup(value => value.TrySendAsync(It.IsAny<PushContext>(), It.IsAny<CancellationToken>()))
                 .Returns(new ValueTask<TransportResult>(accepted));
        var logger = new WarningRecorder();
        await using var services = BuildServices(null, registrations => {
            registrations.AddSingleton(transport.Object);
            registrations.AddSingleton<ILogger<SchedulePushHandler>>(logger);
        });
        var dispatch = new ScheduledPushService(services.GetRequiredService<IRequestDispatcher>());

        var submission = await dispatch.ScheduleSendAsync(new("message", new BroadcastTarget()),
            future ? DateTimeOffset.UtcNow.AddDays(1) : null);

        Assert.Null(submission.Operation);
        Assert.Same(accepted, Assert.Single(submission.Results));
        transport.Verify(value => value.TrySendAsync(It.IsAny<PushContext>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(1, logger.Warnings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Layer", "Integration")]
    public async Task Installed_Scheduler_Failure_Or_Cancellation_Never_Sends_Immediately(bool cancelled) {
        using var source = new CancellationTokenSource();
        var failure = new InvalidOperationException("scheduler submission failed");
        var scheduler = new Mock<IScheduler>();
        scheduler.Setup(value => value.TriggerAsync<PushDispatchJob>(It.IsAny<JobContext>(), source.Token))
                 .Returns(() => {
                     if (!cancelled) return Task.FromException<SchemataJobExecution>(failure);
                     source.Cancel();
                     return Task.FromCanceled<SchemataJobExecution>(source.Token);
                 });
        var transport = new Mock<IPushTransport>();
        await using var services = BuildServices(scheduler.Object, registrations => registrations.AddSingleton(transport.Object));
        var dispatch = new ScheduledPushService(services.GetRequiredService<IRequestDispatcher>());

        var send = dispatch.ScheduleSendAsync(new("message", new BroadcastTarget()), ct: source.Token).AsTask();
        if (cancelled) {
            var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
            Assert.Equal(source.Token, cancellation.CancellationToken);
        } else {
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => send));
        }
        transport.Verify(value => value.TrySendAsync(It.IsAny<PushContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private sealed class WarningRecorder : ILogger<SchedulePushHandler>
    {
        public int Warnings { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) {
            if (logLevel == LogLevel.Warning) Warnings++;
        }
    }

    private sealed class CustomSubscription : SchemataPushSubscription;

    private static ServiceProvider BuildServices(IScheduler? scheduler, Action<IServiceCollection>? configure = null) {
        var services = new ServiceCollection();
        services.AddSchemataJsonSerializer();
        if (scheduler is not null) services.AddSingleton(scheduler);
        services.AddSchemataPush();
        new SchemataPushSchedulingFeature().ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }
}
