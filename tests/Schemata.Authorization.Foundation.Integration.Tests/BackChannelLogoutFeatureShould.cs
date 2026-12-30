using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Features;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Schemata.Core;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;
using LogoutFactory = Schemata.Authorization.Foundation.Integration.Tests.Fixtures.WebAppFactory;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Xunit;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public class BackChannelLogoutFeatureShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discover_A_Custom_Notifier_Without_A_Scheduler(bool sessionSupported) {
        var services = new ServiceCollection();
        ConfigureAuthorization(services, new());
        AddDiscoveryDependencies(services);
        services.AddScoped<ILogoutNotifier>(_ => new CustomCapableNotifier(supported: false, sessionSupported: true));
        services.AddScoped<ILogoutNotifier>(_ => new CustomCapableNotifier(supported: true, sessionSupported));

        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();
        var advisor = Assert.Single(scope.ServiceProvider.GetServices<IDiscoveryAdvisor>(),
            a => a is AdviceDiscoveryBackChannelLogout);
        var discovery = new DiscoveryContext { Document = new() };

        await advisor.AdviseAsync(new AdviceContext(scope.ServiceProvider), discovery, CancellationToken.None);

        Assert.True(discovery.Document.BackchannelLogoutSupported);
        Assert.Equal(sessionSupported, discovery.Document.BackchannelLogoutSessionSupported);
    }

    [Fact]
    public async Task Discovery_Leaves_BackChannel_Flags_Unset_When_BuiltIn_Notifier_Lacks_Scheduler() {
        var services = new ServiceCollection();
        ConfigureAuthorization(services, new());
        AddDiscoveryDependencies(services);
        new BackChannelLogoutFeature<SchemataApplication, SchemataSubjectMapping, SchemataSecurity, SchemataToken>()
            .ConfigureServices(services, new(), new());

        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();
        var advisor = Assert.Single(scope.ServiceProvider.GetServices<IDiscoveryAdvisor>(),
            a => a is AdviceDiscoveryBackChannelLogout);
        var discovery = new DiscoveryContext { Document = new() };

        await advisor.AdviseAsync(new AdviceContext(scope.ServiceProvider), discovery, CancellationToken.None);

        Assert.Null(discovery.Document.BackchannelLogoutSupported);
        Assert.Null(discovery.Document.BackchannelLogoutSessionSupported);
    }

    [Fact]
    public async Task Discovery_Sets_BackChannel_Flags_When_BuiltIn_Notifier_Has_Scheduler() {
        var services = new ServiceCollection();
        ConfigureAuthorization(services, new());
        AddDiscoveryDependencies(services);
        services.AddScoped(_ => Mock.Of<IScheduler>());
        new BackChannelLogoutFeature<SchemataApplication, SchemataSubjectMapping, SchemataSecurity, SchemataToken>()
            .ConfigureServices(services, new(), new());

        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();
        var advisor = Assert.Single(scope.ServiceProvider.GetServices<IDiscoveryAdvisor>(),
            a => a is AdviceDiscoveryBackChannelLogout);
        var discovery = new DiscoveryContext { Document = new() };

        await advisor.AdviseAsync(new AdviceContext(scope.ServiceProvider), discovery, CancellationToken.None);

        Assert.True(discovery.Document.BackchannelLogoutSupported);
        Assert.True(discovery.Document.BackchannelLogoutSessionSupported);
    }

    [Fact]
    public async Task Run_The_Hourly_Authorization_Cleanup_Without_A_Host_Scheduler() {
        var now = new DateTimeOffset(2026, 9, 9, 12, 30, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        await using var factory = new LogoutFactory().WithServices(services => services.AddSingleton<TimeProvider>(clock));
        await using (var scope = factory.Services.CreateAsyncScope()) {
            var services = scope.ServiceProvider;
            Assert.Null(services.GetService<IScheduler>());
            var jobs = services.GetRequiredService<IOptions<SchemataSchedulingOptions>>().Value.Jobs;
            var registration = Assert.Single(jobs, job => job.JobType == typeof(TokenCleanupJob<SchemataToken>));
            var schedule = Assert.IsAssignableFrom<IScheduleDefinition>(registration.Schedule);
            var first = new DateTime(2026, 9, 9, 13, 0, 0, DateTimeKind.Utc);
            Assert.Equal(first, schedule.GetNextRunTime(now.UtcDateTime));
            Assert.Equal(first.AddHours(1), schedule.GetNextRunTime(first.AddMinutes(1)));

            var tokens = services.GetRequiredService<ITokenStore<SchemataToken>>();
            await tokens.CreateAsync(new() { Type = TokenTypes.AccessToken, Status = TokenStatuses.Valid,
                Name = "expired-cleanup-test", ReferenceId = "expired-cleanup-test", ExpireTime = now.AddMinutes(-1).UtcDateTime });
            await tokens.CreateAsync(new() { Type = TokenTypes.AccessToken, Status = TokenStatuses.Valid,
                Name = "active-cleanup-test", ReferenceId = "active-cleanup-test", ExpireTime = now.AddHours(1).UtcDateTime });
            Assert.NotNull(await tokens.FindByReferenceIdAsync("expired-cleanup-test"));

            var registry = new DefaultScheduledJobRegistry();
            registry.RegisterAll([registration.JobType]);
            Assert.Equal("schemata.authorization.token.cleanup", registry.ResolveKey(registration.JobType));
            var jobType = registry.Resolve("schemata.authorization.token.cleanup");
            Assert.NotNull(jobType);
            var job = Assert.IsAssignableFrom<IScheduledJob>(services.GetRequiredService(jobType));
            await job.ExecuteAsync(new(), new AdviceContext(services), CancellationToken.None);
        }

        await using var verify = factory.Services.CreateAsyncScope();
        var store = verify.ServiceProvider.GetRequiredService<ITokenStore<SchemataToken>>();
        Assert.Null(await store.FindByReferenceIdAsync("expired-cleanup-test"));
        Assert.Equal(TokenStatuses.Valid, (await store.FindByReferenceIdAsync("active-cleanup-test"))?.Status);
    }

    private static void AddDiscoveryDependencies(IServiceCollection services) {
        services.AddScoped(_ => Mock.Of<IApplicationManager<SchemataApplication>>());
        services.AddScoped(_ => Mock.Of<ISecurityStore<SchemataSecurity>>());
        services.AddScoped(_ => Mock.Of<ISecretVerifier>());
        services.AddScoped(_ => Mock.Of<ITokenStore<SchemataToken>>());
    }

    private sealed class CustomCapableNotifier(bool supported, bool sessionSupported) : ILogoutNotifier, IBackChannelLogoutCapability
    {
        public ValueTask<BackChannelLogoutSupport> GetSupportAsync(CancellationToken ct = default) =>
            ValueTask.FromResult(new BackChannelLogoutSupport(supported, sessionSupported));

        public Task<LogoutNotificationSnapshot> PrepareAsync(string? subject, string? session, CancellationToken ct = default) =>
            Task.FromResult(new LogoutNotificationSnapshot([], []));

        public Task DispatchAsync(LogoutNotificationSnapshot snapshot, AdviceContext parent, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private static void ConfigureAuthorization(IServiceCollection services, SchemataOptions options) {
        new SchemataAuthorizationFeature<SchemataApplication, SchemataAuthorization, SchemataScope, SchemataSubjectMapping, SchemataSecurity, SchemataToken>()
            .ConfigureServices(services, options, new(), new ConfigurationBuilder().Build(), null!);
    }
}
