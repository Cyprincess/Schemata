using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Common;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Foundation.Jobs;
using Schemata.Push.Skeleton;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;
using static Schemata.Push.Foundation.Integration.Tests.Fixtures.PushSchedulingFixture;

namespace Schemata.Push.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class PushDispatchJobShould
{
    [Theory]
    [InlineData("missing")]
    [InlineData("activation")]
    [InlineData("retry")]
    public async Task Report_Unavailable_Bound_Transport_Without_Losing_Completed_Siblings(string failure) {
        var now = new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);
        var calls = new List<PushAttempt>();
        await using var host = await SqliteScheduleHarness.CreateAsync(now, services => {
            services.AddKeyedSingleton<IPushTransport>("valid", new PushDeliveryShould.RecordingTransport(calls));
            if (failure == "activation") {
                services.AddKeyedScoped<IPushTransport>("unavailable", (_, _) => throw new InvalidOperationException("private configuration"));
            }
        });
        var first = await EnrollAsync(host.Services, "users/1", "valid", "first");
        var unavailable = await EnrollAsync(host.Services, "users/1", "unavailable", "middle");
        var last = await EnrollAsync(host.Services, "users/1", "valid", "last");
        var target = new FixedTarget([new(first.Reference, first.Version), new(unavailable.Reference, unavailable.Version),
            new(last.Reference, last.Version)]);
        var content = PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "message"u8);
        PushDeliveryPlan plan = failure == "retry"
            ? new RetryDelivery(new PushDelivery("retry-id", "restored", unavailable, content, null, PushOptions.Default, Audience: target), 2, 3)
            : new InitialDelivery(new PushNotification("restored", content, target, PushOptions.Default),
                PushMode.Queued, now, null, [], ["valid", "unavailable"], [first, unavailable, last]);
        var execution = new SchemataJobExecution { State = ExecutionState.Running, Attempt = 1 };
        var job = new JobContext { ArgsJson = JsonSerializer.Serialize(plan, SchemataJson.Default), Execution = execution };
        await using var scope = host.Services.CreateAsyncScope();

        await scope.ServiceProvider.GetRequiredService<PushDispatchJob>().ExecuteAsync(job, new AdviceContext(scope.ServiceProvider), default);

        var report = Assert.IsType<PushReport>(JsonSerializer.Deserialize<PushReport>(execution.Output!, SchemataJson.Default));
        var failed = Assert.Single(report.Outcomes, outcome => outcome.Endpoint == unavailable);
        Assert.Equal(TransportStatus.Rejected, failed.Result.Status);
        Assert.Equal(failure == "activation" ? "transport_unavailable" : "transport_not_registered", failed.Result.Reason);
        Assert.Null(failed.Attempt);
        Assert.Null(failed.StartedAt);
        Assert.Null(failed.Retry);
        if (failure == "retry") {
            Assert.Equal("retry-id", failed.DeliveryId);
            Assert.Equal(PushSummary.AllFailed, report.Summary);
            Assert.Single(report.Outcomes);
            Assert.Empty(calls);
        } else {
            Assert.Equal(PushSummary.PartialFailure, report.Summary);
            Assert.Collection(report.Outcomes,
                outcome => Assert.Equal((first, TransportStatus.Accepted), (outcome.Endpoint, outcome.Result.Status)),
                outcome => Assert.Equal(failed, outcome),
                outcome => Assert.Equal((last, TransportStatus.Accepted), (outcome.Endpoint, outcome.Result.Status)));
            Assert.Collection(calls, call => Assert.Equal(first, call.Delivery.Endpoint), call => Assert.Equal(last, call.Delivery.Endpoint));
        }
    }

    [Theory]
    [InlineData(0, "{}", "Missing push execution claim.")]
    [InlineData(-1, "{}", "Missing push execution claim.")]
    [InlineData(2, "{not-valid-json", "Push execution outcome is unknown.")]
    [InlineData(1, null, "Invalid push delivery plan.")]
    [InlineData(1, "", "Invalid push delivery plan.")]
    [InlineData(1, "{broken", "Invalid push delivery plan.")]
    public async Task Refuse_Replay_And_Invalid_Claims_Or_Arguments_Before_Execution(int claim, string? args, string expected) {
        var services = new ServiceCollection();
        services.AddSchemataPush();
        services.AddSchemataJsonSerializer(_ => { });
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var execution = new SchemataJobExecution { State = ExecutionState.Running, Attempt = claim };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<PushDispatchJob>()
            .ExecuteAsync(new JobContext { ArgsJson = args, Execution = execution }, new AdviceContext(scope.ServiceProvider), default));
        Assert.Equal(expected, error.Message);
        Assert.Null(execution.Output);
    }

    [Fact]
    public async Task Preserve_Completed_Deliveries_When_A_Claimed_Job_Is_Canceled_Inside_A_Send() {
        var now = new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);
        using var caller = new CancellationTokenSource();
        var outbound = new Mock<IRequestDispatcher>(MockBehavior.Strict);
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        await using var host = await SqliteScheduleHarness.CreateAsync(now, services => {
            services.AddKeyedSingleton("partner", transport.Object);
            services.AddSingleton(outbound.Object);
        });
        var first = await EnrollAsync(host.Services, "users/1", "partner", "a");
        var second = await EnrollAsync(host.Services, "users/1", "partner", "b");
        transport.Setup(value => value.TrySendAsync(It.Is<PushAttempt>(attempt => attempt.Delivery.Endpoint == first), caller.Token))
                 .ReturnsAsync(new TransportResult(TransportStatus.Accepted, Receipt: "first-receipt"));
        transport.Setup(value => value.TrySendAsync(It.Is<PushAttempt>(attempt => attempt.Delivery.Endpoint == second), caller.Token))
                 .Returns(() => {
                     caller.Cancel();
                     return ValueTask.FromCanceled<TransportResult>(caller.Token);
                 });
        PushDeliveryPlan plan = new InitialDelivery(new PushNotification("restored", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "hello"u8),
            new FixedTarget([new(first.Reference, first.Version), new(second.Reference, second.Version)]), PushOptions.Default),
            PushMode.Queued, now, null, [], ["partner"], [first, second]);
        var execution = new SchemataJobExecution { State = ExecutionState.Running, Attempt = 1 };
        var job = new JobContext { ArgsJson = JsonSerializer.Serialize(plan, SchemataJson.Default), Execution = execution };
        await using var scope = host.Services.CreateAsyncScope();
        var dispatch = scope.ServiceProvider.GetRequiredService<PushDispatchJob>();

        var error = await Assert.ThrowsAsync<PushExecutionCanceledException>(() =>
            dispatch.ExecuteAsync(job, new AdviceContext(scope.ServiceProvider), caller.Token));

        Assert.Equal(caller.Token, error.CancellationToken);
        var completed = Assert.Single(error.PartialReport.Outcomes);
        Assert.Equal((first, TransportStatus.Accepted, "first-receipt"), (completed.Endpoint, completed.Result.Status, completed.Result.Receipt));
        Assert.Null(execution.Output);
        outbound.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("{\"merchantId\":\"first\",\"merchantId\":null}")]
    [InlineData("{\"merchantId\":42}")]
    [InlineData(null)]
    [InlineData("cancel")]
    public async Task Mask_Stored_Input_Errors_And_Unexpected_Policy_Failures(string? parameters) {
        var now = new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);
        using var caller = new CancellationTokenSource();
        var cancel = parameters == "cancel";
        var resolver = new Mock<IPushTargetResolver>(MockBehavior.Strict);
        resolver.Setup(r => r.ResolveAsync(It.IsAny<PushTarget>(), caller.Token))
                .Returns(() => {
                    if (!cancel) throw new InvalidOperationException("private routing details");
                    caller.Cancel();
                    return ValueTask.FromCanceled<IReadOnlyList<PushEndpoint>>(caller.Token);
                });
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        await using var host = await SqliteScheduleHarness.CreateAsync(now, services => {
            services.AddKeyedSingleton("partner", transport.Object);
            services.AddKeyedSingleton(("partner", "merchant"), resolver.Object);
        });
        var plan = new InitialDelivery(new PushNotification("restored", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "message"u8),
            new CustomTarget("merchant", new Dictionary<string, string?>()), PushOptions.Default), PushMode.Queued, now, null, [], ["partner"], []);
        var args = JsonSerializer.Serialize<PushDeliveryPlan>(plan, SchemataJson.Default);
        if (parameters is not null && !cancel) args = args.Replace("\"params\":{}", "\"params\":" + parameters, StringComparison.Ordinal);
        var execution = new SchemataJobExecution { State = ExecutionState.Running, Attempt = 1 };
        await using var scope = host.Services.CreateAsyncScope();
        var execute = () => scope.ServiceProvider.GetRequiredService<PushDispatchJob>()
            .ExecuteAsync(new JobContext { ArgsJson = args, Execution = execution }, new AdviceContext(scope.ServiceProvider), caller.Token);
        if (cancel) {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(execute);
            Assert.Equal(caller.Token, error.CancellationToken);
        } else {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(execute);
            Assert.Equal(parameters is null ? "Push execution failed." : "Invalid push delivery plan.", error.Message);
            Assert.DoesNotContain("private routing details", error.Message);
        }
        resolver.Verify(r => r.ResolveAsync(It.IsAny<PushTarget>(), caller.Token), parameters is null || cancel ? Times.Once() : Times.Never());
        Assert.Null(execution.Output);
        transport.VerifyNoOtherCalls();
    }
}
