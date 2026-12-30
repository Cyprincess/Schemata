using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Event.Foundation.Features;
using Schemata.Event.Skeleton;
using Schemata.Scheduling.Event.Attributes;
using Schemata.Scheduling.Event.Events;
using Schemata.Scheduling.Event.Features;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Event.Integration.Tests;

public sealed class EventPublishingJobLifecycleObserverShould
{
    [Fact]
    public async Task Publishes_Each_Lifecycle_Transition_Once_With_Its_Stable_Event_Name() {
        const string name = "jobs/a";
        using var caller = new CancellationTokenSource();
        var events = new Mock<IEventBus>(MockBehavior.Strict);
        var services = new ServiceCollection()
            .AddSingleton(events.Object)
            .AddSingleton(Mock.Of<IScheduledJobRegistry>());
        new SchemataEventFeature().ConfigureServices(services, new(), new(), null!, null!);
        var bridge = new SchemataSchedulingEventFeature();
        bridge.ConfigureServices(services, new(), new(), null!, null!);
        bridge.ConfigureServices(services, new(), new(), null!, null!);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var eventTypes = scope.ServiceProvider.GetRequiredService<IEventTypeRegistry>();
        var job = new SchemataJob { CanonicalName = name };
        var context = new JobContext { Job = name };

        await ExpectAsync<JobScheduled>("scheduled", value => value.Job, observer => observer.OnScheduledAsync(job, caller.Token));
        await ExpectAsync<JobUnscheduled>("unscheduled", value => value.Job, observer => observer.OnUnscheduledAsync(job, caller.Token));
        await ExpectAsync<JobTriggered>("triggered", value => value.Job, observer => observer.OnTriggeredAsync(job, context, caller.Token));
        await ExpectAsync<JobCompleted>("completed", value => value.Job, observer => observer.OnSucceededAsync(job, context, caller.Token));
        await ExpectAsync<JobFailed>("failed", value => value.Job, observer => observer.OnFailedAsync(job, context, new InvalidOperationException("failed"), caller.Token));
        await ExpectAsync<JobBlocked>("blocked", value => value.Job, observer => observer.OnBlockedAsync(job, context, caller.Token));
        await ExpectAsync<JobSkipped>("skipped", value => value.Job, observer => observer.OnSkippedAsync(job, context, caller.Token));
        events.VerifyNoOtherCalls();

        async Task ExpectAsync<T>(string suffix, Func<T, string?> jobName, Func<IJobLifecycleObserver, Task> transition)
            where T : IEvent {
            events.Setup(bus => bus.PublishAsync(It.IsAny<T>(), caller.Token))
                .Callback((T emitted, CancellationToken _) => {
                    Assert.Equal(name, jobName(emitted));
                    Assert.Equal($"schemata/scheduling/job.{suffix}", eventTypes.RequireName(emitted.GetType()));
                }).Returns(Task.CompletedTask);
            foreach (var observer in scope.ServiceProvider.GetServices<IJobLifecycleObserver>()) {
                await transition(observer);
            }
            events.Verify(bus => bus.PublishAsync(It.IsAny<T>(), caller.Token), Times.Once);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Per_Job_Block_Overrides_An_Allowing_Attribute_And_Default(bool blocked) {
        const string name = "jobs/allowed";
        var events = new Mock<IEventBus>(MockBehavior.Strict);
        if (!blocked) {
            events.Setup(bus => bus.PublishAsync(It.Is<JobCompleted>(value => value.Job == name), CancellationToken.None))
                .Returns(Task.CompletedTask);
        }
        var registry = new Mock<IScheduledJobRegistry>();
        registry.Setup(registry => registry.Resolve("explicitly-allowed")).Returns(typeof(ExplicitlyAllowedJob));
        var services = new ServiceCollection()
            .AddSingleton(events.Object)
            .AddSingleton(registry.Object)
            .Configure<SchemataSchedulingEventOptions>(options => {
                options.DefaultPublishEventResult = AdviseResult.Continue;
                if (blocked) options.Jobs[typeof(ExplicitlyAllowedJob)] = new() { Result = AdviseResult.Block };
            });
        new SchemataSchedulingEventFeature().ConfigureServices(services, new(), new(), null!, null!);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var observer = scope.ServiceProvider.GetRequiredService<IJobLifecycleObserver>();
        var job = new SchemataJob { CanonicalName = name, JobKey = "explicitly-allowed" };

        await observer.OnSucceededAsync(job, new JobContext { Job = name });

        events.Verify(bus => bus.PublishAsync(It.IsAny<JobCompleted>(), CancellationToken.None), blocked ? Times.Never() : Times.Once());
        events.VerifyNoOtherCalls();
    }

    [PublishEvent(AdviseResult.Continue)]
    private sealed class ExplicitlyAllowedJob;
}
