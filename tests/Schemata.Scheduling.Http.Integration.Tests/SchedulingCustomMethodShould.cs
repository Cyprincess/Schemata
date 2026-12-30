using System;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Foundation.Commands;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;
using Schemata.Tests.SchedulingTransport;

namespace Schemata.Scheduling.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class SchedulingCustomMethodShould
{

    [Fact]
    public async Task RunJob_Returns_The_Selected_Schedulers_Operation() {
        const string name = "run";
        using var factory = new SchedulingLinkFactory();
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => {
            services.RemoveAll<IScheduler<SchemataJob, SchemataJobExecution>>();
            services.AddSingleton<IScheduler<SchemataJob, SchemataJobExecution>>(
                new SelectedScheduler($"jobs/{name}", "http-selected", "reports/http-selected"));
        }));
        await SeedAsync(new SchemataJob {
            Uid = Guid.NewGuid(), Name = name, CanonicalName = $"jobs/{name}", JobKey = SecurityProbeJob.Key, State = JobState.Active,
            Subject = "reports/daily",
        }, host.Services);

        using var client = host.CreateClient();
        using var response = await client.PostAsJsonAsync($"/v1/jobs/{name}:run", new RunJobRequest());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var operation = await response.Content.ReadFromJsonAsync<Operation>(SchemataJson.Default);
        Assert.NotNull(operation);
        Assert.Equal("operations/http-selected", operation.Name ?? operation.CanonicalName);
        Assert.Equal("reports/http-selected", operation.Metadata?.Subject);
    }

    [Fact]
    public async Task RunJob_Unrunnable_And_Missing_Return_Expected_Statuses() {
        const string name = "unrunnable";
        using var factory = new SchedulingLinkFactory();
        await SeedAsync(new SchemataJob {
            Uid = Guid.NewGuid(), Name = name, CanonicalName = $"jobs/{name}", JobKey = "missing-job-type", State = JobState.Active,
        }, factory.Services);
        using var client = factory.CreateClient();

        using var unrunnable = await client.PostAsJsonAsync($"/v1/jobs/{name}:run", new RunJobRequest());
        using var missing = await client.PostAsJsonAsync("/v1/jobs/missing:run", new RunJobRequest());

        Assert.Equal(HttpStatusCode.PreconditionFailed, unrunnable.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task CancelOperation_Uses_Route_Target_Over_Request_Payload() {
        using var factory = new SchedulingLinkFactory();
        using var client = factory.CreateClient();
        var execution     = Execution(ExecutionState.Pending, DateTime.UtcNow.AddHours(1));
        var payloadTarget = Execution(ExecutionState.Pending, DateTime.UtcNow.AddHours(1));
        await SeedAsync(execution, factory.Services);
        await SeedAsync(payloadTarget, factory.Services);

        using var response = await client.PostAsJsonAsync(
            $"/v1/operations/{execution.Name}:cancel", new { name = payloadTarget.CanonicalName });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var operation = await response.Content.ReadFromJsonAsync<Operation>(SchemataJson.Default);
        Assert.NotNull(operation);
        Assert.Equal(execution.CanonicalName, operation.Name ?? operation.CanonicalName);
        Assert.True(operation.Done);
        Assert.NotNull(operation.Error);
        Assert.Equal(1, operation.Error.Code);

        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
        Assert.Equal(ExecutionState.Pending, (await repository.FirstOrDefaultAsync(
            query => query.Where(row => row.CanonicalName == payloadTarget.CanonicalName)))?.State);
    }

    [Fact]
    public async Task CancelOperation_Terminal_And_Missing_Return_Expected_Statuses() {
        using var factory = new SchedulingLinkFactory();
        using var client = factory.CreateClient();
        var execution = Execution(ExecutionState.Succeeded, DateTime.UtcNow.AddHours(-1));
        await SeedAsync(execution, factory.Services);

        using var terminal = await client.PostAsJsonAsync(
            $"/v1/operations/{execution.Name}:cancel", new { name = execution.CanonicalName });
        using var missing = await client.PostAsJsonAsync(
            "/v1/operations/missing:cancel", new { name = "operations/missing" });

        Assert.Equal(HttpStatusCode.PreconditionFailed, terminal.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task WaitOperation_Returns_Terminal_Immediately_And_Pending_At_The_Body_Timeout() {
        var clock = new WaitClock();
        using var baseline = new SchedulingLinkFactory();
        using var factory = baseline.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => {
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
            services.PostConfigure<SchemataSchedulingOptions>(options => options.OperationPollInterval = WaitClock.PollInterval);
        }));
        using var client = factory.CreateClient();
        var now = clock.GetUtcNow().UtcDateTime;
        var terminal = Execution(ExecutionState.Succeeded, now.AddHours(-1));
        terminal.EndTime = now;
        var pending = Execution(ExecutionState.Pending, now.AddHours(1));
        await SeedAsync(terminal, factory.Services);
        await SeedAsync(pending, factory.Services);
        var request = new { timeout = TimeSpan.FromMilliseconds(50) };
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using var doneResponse = await client.PostAsJsonAsync($"/v1/operations/{terminal.Name}:wait", request, bound.Token);
        Assert.Equal(HttpStatusCode.OK, doneResponse.StatusCode);
        var done = await doneResponse.Content.ReadFromJsonAsync<Operation>(SchemataJson.Default, bound.Token);
        Assert.NotNull(done);
        Assert.Equal(terminal.CanonicalName, done.Name ?? done.CanonicalName);
        Assert.True(done.Done);

        var openRequest = client.PostAsJsonAsync($"/v1/operations/{pending.Name}:wait", request, bound.Token);
        try {
            Assert.Same(clock.PollScheduled, await Task.WhenAny(clock.PollScheduled, openRequest).WaitAsync(bound.Token));
            clock.Advance(TimeSpan.FromMilliseconds(49));
            Assert.False(openRequest.IsCompleted);
            clock.Advance(TimeSpan.FromMilliseconds(1));

            using var openResponse = await openRequest.WaitAsync(bound.Token);
            Assert.Equal(HttpStatusCode.OK, openResponse.StatusCode);
            var open = await openResponse.Content.ReadFromJsonAsync<Operation>(SchemataJson.Default, bound.Token);
            Assert.NotNull(open);
            Assert.Equal(pending.CanonicalName, open.Name ?? open.CanonicalName);
            Assert.False(open.Done);
        } finally {
            await bound.CancelAsync();
        }
    }

    [Fact]
    public async Task WaitOperation_Missing_Returns_NotFound() {
        using var factory = new SchedulingLinkFactory();
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync(
            "/v1/operations/missing:wait",
            new WaitOperationRequest { Timeout = TimeSpan.FromMilliseconds(10) });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private sealed class WaitClock() : FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero))
    {
        public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(731);

        private readonly TaskCompletionSource _pollScheduled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task PollScheduled => _pollScheduled.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == PollInterval) _pollScheduled.TrySetResult();
            return timer;
        }
    }

    private static async Task SeedAsync<TEntity>(TEntity entity, IServiceProvider services) where TEntity : class {
        using var scope = services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<TEntity>>();
        await repository.AddAsync(entity);
        await repository.CommitAsync();
    }

    private static SchemataJobExecution Execution(ExecutionState state, DateTime start) {
        var uid  = Guid.NewGuid();
        var name = uid.ToString("n");
        return new() {
            Uid = uid, Name = name, CanonicalName = $"operations/{name}", State = state,
            StartTime = start, Method = "test",
        };
    }
}
