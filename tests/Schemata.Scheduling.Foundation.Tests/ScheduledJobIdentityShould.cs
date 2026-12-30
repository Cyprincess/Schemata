using Schemata.Scheduling.Foundation.Tests.Fixtures;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Foundation.Tests;

public class ScheduledJobIdentityShould
{
    private static readonly char[] Unaddressable = ['`', '[', ']', ',', '=', ' ', '/'];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reject_Conflicting_Key_Without_Changing_Either_Mapping(bool reverse) {
        var registry = new DefaultScheduledJobRegistry();
        var first = reverse ? typeof(DeclaredProbeJob) : typeof(ProbeJob<ProbePayload>);
        var second = reverse ? typeof(ProbeJob<ProbePayload>) : typeof(DeclaredProbeJob);
        registry.Register(first, "shared");
        registry.Register(first, "shared");
        Assert.Throws<InvalidOperationException>(() => registry.Register(second, "shared"));
        Assert.Equal(first, registry.Resolve("shared"));
        Assert.Equal("shared", registry.ResolveKey(first));
        Assert.Null(registry.ResolveKey(second));
        registry.RegisterAll([second]);
        var other = registry.ResolveKey(second);
        Assert.NotNull(other);
        Assert.NotEqual("shared", other);
        Assert.Equal(second, registry.Resolve(other));
    }

    [Fact]
    public void Reject_An_Occupied_Replacement_Without_Unbinding_The_Current_Key() {
        var registry = new DefaultScheduledJobRegistry();
        registry.Register<DeclaredProbeJob>("first");
        registry.Register<ProbeJob<ProbePayload>>("second");

        Assert.Throws<InvalidOperationException>(() => registry.Register<DeclaredProbeJob>("second"));

        Assert.Equal(typeof(DeclaredProbeJob), registry.Resolve("first"));
        Assert.Equal("first", registry.ResolveKey(typeof(DeclaredProbeJob)));
        Assert.Equal(typeof(ProbeJob<ProbePayload>), registry.Resolve("second"));
        Assert.Equal("second", registry.ResolveKey(typeof(ProbeJob<ProbePayload>)));
    }

    [Fact]
    public void Unregistered_Type_And_Unknown_Key_Return_Null_Without_Auto_Registering() {
        var registry = new DefaultScheduledJobRegistry();

        Assert.Null(registry.ResolveKey(typeof(DeclaredProbeJob)));
        Assert.Null(registry.Resolve(DeclaredProbeJob.JobKey));
        Assert.Null(registry.ResolveKey(typeof(ProbeJob<ProbePayload>)));
        Assert.Null(registry.Resolve("Schemata.Scheduling.Foundation.Tests.Fixtures.ProbeJob.ProbePayload"));
    }

    [Theory]
    [InlineData(typeof(string))]
    [InlineData(typeof(IScheduledJob))]
    [InlineData(typeof(AbstractJob))]
    [InlineData(typeof(ProbeJob<>))]
    public void Resolver_Only_Admits_Concrete_Closed_Jobs(Type invalidType) {
        var invalid = new Mock<IScheduledJobKeyResolver>();
        invalid.Setup(r => r.ResolveType("invalid")).Returns(invalidType);
        invalid.Setup(r => r.ResolveType("valid")).Returns(invalidType);
        var valid = new Mock<IScheduledJobKeyResolver>();
        valid.Setup(r => r.ResolveType("valid")).Returns(typeof(DeclaredProbeJob));
        var registry = new DefaultScheduledJobRegistry([invalid.Object, valid.Object]);

        Assert.Null(registry.Resolve("invalid"));
        Assert.Equal(typeof(DeclaredProbeJob), registry.Resolve("valid"));
        Assert.Equal("valid", registry.ResolveKey(typeof(DeclaredProbeJob)));
    }

    private abstract class AbstractJob : IScheduledJob
    {
        public abstract Task ExecuteAsync(JobContext context, Schemata.Abstractions.Advisors.AdviceContext parent, CancellationToken ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Resolver_Conflicts_Preserve_Accepted_Inverse_Indexes(bool typeFirst) {
        var resolver = new Mock<IScheduledJobKeyResolver>();
        resolver.Setup(r => r.ResolveKey(typeof(DeclaredProbeJob))).Returns("resolver-key");
        resolver.Setup(r => r.ResolveType("resolver-key")).Returns(typeof(DeclaredProbeJob));
        resolver.Setup(r => r.ResolveType("second-key")).Returns(typeof(DeclaredProbeJob));
        var registry = new DefaultScheduledJobRegistry([resolver.Object]);
        if (typeFirst) registry.ResolveKey(typeof(DeclaredProbeJob));
        else registry.Resolve("resolver-key");
        Assert.Null(registry.Resolve("second-key"));
        Assert.Equal("resolver-key", registry.ResolveKey(typeof(DeclaredProbeJob)));
        Assert.Equal(typeof(DeclaredProbeJob), registry.Resolve("resolver-key"));
        resolver.Setup(r => r.ResolveKey(typeof(ProbeJob<ProbePayload>))).Returns("resolver-key");
        Assert.Throws<InvalidOperationException>(() => registry.ResolveKey(typeof(ProbeJob<ProbePayload>)));
        resolver.Setup(r => r.ResolveKey(typeof(ProbeJob<ProbePayload>))).Returns("other-key");
        Assert.Equal("other-key", registry.ResolveKey(typeof(ProbeJob<ProbePayload>)));
        Assert.Equal(typeof(ProbeJob<ProbePayload>), registry.Resolve("other-key"));
        Assert.Equal(typeof(DeclaredProbeJob), registry.Resolve("resolver-key"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reject_A_Blank_Resolver_Key_Without_Binding_It(bool bulkRegistration) {
        var resolver = new Mock<IScheduledJobKeyResolver>();
        var job = typeof(DeclaredProbeJob);
        resolver.Setup(r => r.ResolveKey(job)).Returns(" \t");
        var registry = new DefaultScheduledJobRegistry([resolver.Object]);

        if (bulkRegistration) {
            Assert.Throws<ArgumentException>(() => registry.RegisterAll([job]));
        } else {
            Assert.Throws<ArgumentException>(() => registry.ResolveKey(job));
        }

        resolver.Setup(r => r.ResolveKey(job)).Returns("corrected-key");
        Assert.Equal("corrected-key", registry.ResolveKey(job));
        Assert.Equal(job, registry.Resolve("corrected-key"));
    }

    [Fact]
    public void Bulk_Registration_Preserves_An_Explicit_Accepted_Key() {
        var registry = new DefaultScheduledJobRegistry();
        registry.Register<DeclaredProbeJob>("explicit");
        registry.RegisterAll([typeof(DeclaredProbeJob)]);
        Assert.Equal("explicit", registry.ResolveKey(typeof(DeclaredProbeJob)));
        Assert.Equal(typeof(DeclaredProbeJob), registry.Resolve("explicit"));
    }

    [Fact]
    public async Task Initial_Periodic_Schedule_Uses_Selected_Clock() {
        var instant = new DateTimeOffset(2042, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new Mock<TimeProvider>();
        clock.Setup(t => t.GetUtcNow()).Returns(instant);
        SchemataJob? armed = null;
        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>();
        scheduler.Setup(s => s.ScheduleAsync(It.IsAny<SchemataJob>(), null, It.IsAny<Schemata.Abstractions.Advisors.AdviceContext>(), It.IsAny<CancellationToken>(), null))
            .Callback<SchemataJob, IReadOnlyDictionary<string, string?>?, Schemata.Abstractions.Advisors.AdviceContext, CancellationToken, ScheduleRevision?>(
                (job, _, _, _, _) => armed = job)
            .Returns(Task.CompletedTask);
        var options = new SchemataSchedulingOptions();
        options.Jobs.Add(new(typeof(DeclaredProbeJob), new PeriodicSchedule(TimeSpan.FromMinutes(3))));
        using var services = EmptyStores();
        var initializer = new SchedulingInitializer<SchemataJob, SchemataJobExecution>(scheduler.Object, Options.Create(options), services,
            new DefaultScheduledJobRegistry(), time: clock.Object);
        await initializer.StartAsync(CancellationToken.None);
        Assert.NotNull(armed);
        Assert.Equal(instant.UtcDateTime.AddMinutes(3), armed.NextRunTime);
        await initializer.StopAsync(CancellationToken.None);
    }

    [Fact]
    public void DropAssemblyQualificationAndArity_FromAClosedGenericJobKey() {
        var registry = new DefaultScheduledJobRegistry();
        registry.RegisterAll([typeof(ProbeJob<ProbePayload>)]);
        var key = registry.ResolveKey(typeof(ProbeJob<ProbePayload>));

        Assert.Equal("Schemata.Scheduling.Foundation.Tests.Fixtures.ProbeJob.ProbePayload", key);
    }

    [Fact]
    public void Keep_A_Closed_Generic_Job_Key_Addressable() {
        var registry = new DefaultScheduledJobRegistry();
        registry.RegisterAll([typeof(ProbeJob<ProbePayload>)]);
        var key = registry.ResolveKey(typeof(ProbeJob<ProbePayload>));

        Assert.NotNull(key);

        Assert.True(key.Length < 128, $"Derived key is {key.Length} characters: {key}");
        Assert.Equal(-1, key.IndexOfAny(Unaddressable));
    }

    [Fact]
    public void Resolve_A_Closed_Generic_Job_Back_From_Its_Derived_Key() {
        var registry = new DefaultScheduledJobRegistry();
        registry.RegisterAll([typeof(ProbeJob<ProbePayload>)]);
        var key      = registry.ResolveKey(typeof(ProbeJob<ProbePayload>));

        Assert.NotNull(key);

        Assert.Equal(typeof(ProbeJob<ProbePayload>), registry.Resolve(key));
    }

    [Fact]
    public void PreferTheDeclaredKey_OverDerivation() {
        var registry = new DefaultScheduledJobRegistry();
        registry.RegisterAll([typeof(DeclaredProbeJob)]);

        Assert.Equal(DeclaredProbeJob.JobKey, registry.ResolveKey(typeof(DeclaredProbeJob)));
        Assert.Equal(typeof(DeclaredProbeJob), registry.Resolve(DeclaredProbeJob.JobKey));
    }

    [Fact]
    public void PreferAKeyResolver_OverTheDeclaredKey() {
        var resolver = new Mock<IScheduledJobKeyResolver>();
        resolver.Setup(r => r.ResolveKey(typeof(DeclaredProbeJob))).Returns("resolver.owned");

        var registry = new DefaultScheduledJobRegistry([resolver.Object]);

        Assert.Equal("resolver.owned", registry.ResolveKey(typeof(DeclaredProbeJob)));
    }

    [Fact]
    public async Task ArmConfiguredJobs_ByScheduleSlot_WithoutAssigningResourceNames() {
        var armed = new List<SchemataJob>();

        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>();
        scheduler.Setup(s => s.StartAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        scheduler.Setup(s => s.StopAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        scheduler.Setup(s => s.ScheduleAsync(It.IsAny<SchemataJob>(), null, It.IsAny<Schemata.Abstractions.Advisors.AdviceContext>(), It.IsAny<CancellationToken>(), null))
                 .Callback((SchemataJob job, IReadOnlyDictionary<string, string?>? _, Schemata.Abstractions.Advisors.AdviceContext _,
                             CancellationToken _, ScheduleRevision? _) => armed.Add(job))
                 .Returns(Task.CompletedTask);

        var options = new SchemataSchedulingOptions();
        options.Jobs.Add(new(typeof(ProbeJob<ProbePayload>), new CronSchedule("0 * * * *")));
        options.Jobs.Add(new(typeof(DeclaredProbeJob), new CronSchedule("0 * * * *")));

        using var services = EmptyStores();
        var initializer = new SchedulingInitializer<SchemataJob, SchemataJobExecution>(scheduler.Object, Options.Create(options), services,
                                                    new DefaultScheduledJobRegistry());
        await initializer.StartAsync(CancellationToken.None);
        await initializer.StopAsync(CancellationToken.None);

        Assert.Equal(2, armed.Count);
        Assert.All(armed, job => {
            Assert.Null(job.Name);
            Assert.Equal($"registration:{job.JobKey}", job.Key);
        });
        Assert.Equal(["Schemata.Scheduling.Foundation.Tests.Fixtures.ProbeJob.ProbePayload", DeclaredProbeJob.JobKey],
                     armed.Select(job => job.JobKey));
    }

    private static ServiceProvider EmptyStores() {
        var store = new Mock<IJobExecutionStore<SchemataJob, SchemataJobExecution>>(MockBehavior.Strict);
        store.Setup(value => value.ListActiveJobsAsync(It.IsAny<CancellationToken>()))
             .Returns(AsyncEnumerable.Empty<SchemataJob>());
        store.Setup(value => value.FailOrphanedRunningAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
             .Returns(Task.CompletedTask);
        return new ServiceCollection().AddSingleton(store.Object).BuildServiceProvider();
    }
}