using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Common;
using Schemata.Core;
using Schemata.Dispatch;
using Schemata.Push.Foundation;
using Schemata.Push.Foundation.Builders;
using Schemata.Push.Foundation.Jobs;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Models;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Push.Foundation.Integration.Tests;

public sealed class PushContentShould
{
    private const string TestBytesContract = "test.bytes.v1";
    private const string RefContract       = "test.ref.v1";

    [Fact]
    public async Task Restore_Scheduled_Job_In_New_Scope_With_Identical_Bytes_Contract_And_MediaType() {
        var payload = new byte[] { 0, 255, 1, 128 };
        var version = Guid.NewGuid();
        var endpoint = new PushEndpoint("partner", "merchants/acme/hook-1", version);

        PushAttempt? received = null;
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
                 .Callback((PushAttempt attempt, CancellationToken _) => received = attempt)
                 .ReturnsAsync(new TransportResult(TransportStatus.Accepted, Receipt: "rcpt-1"));

        var targets = new Mock<IPushTargetResolver>(MockBehavior.Strict);
        targets.Setup(r => r.ResolveAsync(It.IsAny<PushTarget>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync([endpoint]);
        targets.Setup(r => r.CheckAsync(endpoint, It.IsAny<CancellationToken>()))
               .ReturnsAsync((TransportStatus?)null);

        JobContext? staged = null;
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        scheduler.Setup(s => s.TriggerAsync<PushDispatchJob>(It.IsAny<JobContext>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                 .Callback((JobContext job, AdviceContext _, CancellationToken _) => staged = job)
                 .ReturnsAsync((JobContext job, AdviceContext _, CancellationToken _) => new SchemataJobExecution {
                     Uid           = Guid.NewGuid(),
                     CanonicalName = "operations/push-17",
                     Method        = job.Method,
                     StartTime     = job.StartTime ?? DateTime.UtcNow,
                     State         = ExecutionState.Pending,
                 });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSchemataJsonSerializer();
        services.AddSchemataPush();
        services.AddKeyedSingleton("partner", transport.Object);
        services.AddKeyedSingleton(("partner", "partner-devices"), targets.Object);
        services.AddSingleton(scheduler.Object);
        await using var root = services.BuildServiceProvider();

        var due = DateTimeOffset.UtcNow.AddMinutes(10);
        await using (var submitScope = root.CreateAsyncScope()) {
            var buffer  = (byte[])payload.Clone();
            var content = PushContent.FromBytes(TestBytesContract, PushConstants.MediaTypes.OctetStream, buffer);
            buffer[0]   = 99; // Mutating caller buffer after transfer must not affect frozen PushContent.

            var service = submitScope.ServiceProvider.GetRequiredService<IPushService>();
            var result = await service.ScheduleAsync(
                new PushNotification("payment-17", content, new CustomTarget("partner-devices", new Dictionary<string, string?>()), PushOptions.Default),
                due);

            var accepted = Assert.IsType<PushAccepted>(result);
            Assert.Equal("payment-17", accepted.NotificationId);
            Assert.Equal(due.UtcDateTime, accepted.Operation.Metadata?.StartTime);
        }

        Assert.NotNull(staged);
        await using (var execScope = root.CreateAsyncScope()) {
            staged.Execution = new SchemataJobExecution { Uid = Guid.NewGuid(), Attempt = 1, State = ExecutionState.Running };
            await new PushDispatchJob().ExecuteAsync(staged, new AdviceContext(execScope.ServiceProvider), CancellationToken.None);
        }

        Assert.NotNull(received);
        Assert.Equal(TestBytesContract, received.Delivery.Content.Contract);
        Assert.Equal(PushConstants.MediaTypes.OctetStream, received.Delivery.Content.MediaType);
        Assert.Equal(payload, received.Delivery.Content.Bytes.ToArray());
        Assert.Equal(endpoint, received.Delivery.Endpoint);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reject_A_Custom_Audience_With_No_Installed_Provider_Before_Sending(bool external) {
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        var resolver = new Mock<IPushTargetResolver>(MockBehavior.Strict);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSchemataPush();
        services.AddKeyedSingleton("installed", transport.Object);
        services.AddKeyedSingleton(("missing", "delivery"), resolver.Object);
        await using var host = services.BuildServiceProvider();
        await using var scope = host.CreateAsyncScope();

        var provider = scope.ServiceProvider;
        InvalidArgumentException error;
        if (external) {
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "owners/one")], "Test"));
            var wire = new SendPushWireRequest {
                Id = "n-2",
                Mode = "immediate",
                Content = new(PushConstants.Content.Bytes, PushConstants.MediaTypes.OctetStream, [1]),
                Target = new("custom", CustomKind: "delivery"),
            };
            error = await Assert.ThrowsAsync<InvalidArgumentException>(() => provider.GetRequiredService<IRequestDispatcher>()
                .SendAsync<SendPushControlRequest, PushResult>(new(principal, wire, DateTimeOffset.UtcNow)));
        } else {
            error = await Assert.ThrowsAsync<InvalidArgumentException>(() => provider.GetRequiredService<IPushService>()
                .SendAsync(new PushNotification("n-2", PushContent.FromBytes(PushConstants.Content.Bytes, PushConstants.MediaTypes.OctetStream, [1]),
                    new CustomTarget("delivery", new Dictionary<string, string?>()), PushOptions.Default)).AsTask());
        }

        var detail = Assert.Single(error.Details!.OfType<ErrorInfoDetail>());
        Assert.Equal("target.custom_kind", detail.Metadata!["field"]);
        resolver.VerifyNoOtherCalls();
        transport.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Content_Reference_Rejects_Wrong_Version_And_Chained_References_Without_Calling_Transport() {
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);

        var badVersionResolver = new Mock<IPushContentResolver>(MockBehavior.Strict);
        badVersionResolver.Setup(r => r.ResolveAsync(It.IsAny<PushContent>(), It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>()))
                          .ThrowsAsync(new InvalidOperationException("requested content version no longer exists"));

        var chainedResolver = new Mock<IPushContentResolver>(MockBehavior.Strict);
        chainedResolver.Setup(r => r.ResolveAsync(It.IsAny<PushContent>(), It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>()))
                       .ReturnsAsync(new PushContent(RefContract, "application/octet-stream", new byte[] { 1 }));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSchemataPush();
        services.AddKeyedSingleton("partner", transport.Object);
        var endpoint = new PushEndpoint("partner", "devices/one", Guid.NewGuid());
        var targets  = new Mock<IPushTargetResolver>(MockBehavior.Strict);
        targets.Setup(r => r.ResolveAsync(It.IsAny<PushTarget>(), It.IsAny<CancellationToken>())).ReturnsAsync([endpoint]);
        targets.Setup(r => r.CheckAsync(endpoint, It.IsAny<CancellationToken>())).ReturnsAsync((TransportStatus?)null);
        services.AddKeyedSingleton(("partner", "partner-devices"), targets.Object);
        services.AddKeyedSingleton(RefContract, badVersionResolver.Object);
        services.AddKeyedSingleton("chained.ref.v1", chainedResolver.Object);
        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();
        var badVersionResult = Assert.IsType<PushExecuted>(await push.SendAsync(new PushNotification(
            "n-ref-missing",
            new(RefContract, "application/octet-stream", "ver:old"u8.ToArray()),
            new CustomTarget("partner-devices", new Dictionary<string, string?>()),
            PushOptions.Default)));
        var badOutcome = Assert.Single(badVersionResult.Report.Outcomes);
        Assert.Equal(TransportStatus.Rejected, badOutcome.Result.Status);
        Assert.Equal("content_unavailable", badOutcome.Result.Reason);
        Assert.Null(badOutcome.Attempt);
        Assert.Null(badOutcome.StartedAt);

        var chainedResult = Assert.IsType<PushExecuted>(await push.SendAsync(new PushNotification(
            "n-ref-chained",
            new("chained.ref.v1", "application/octet-stream", "ver:1"u8.ToArray()),
            new CustomTarget("partner-devices", new Dictionary<string, string?>()),
            PushOptions.Default)));
        var chainedOutcome = Assert.Single(chainedResult.Report.Outcomes);
        Assert.Equal(TransportStatus.Rejected, chainedOutcome.Result.Status);
        Assert.Equal("chained_content_reference", chainedOutcome.Result.Reason);
        Assert.Null(chainedOutcome.Attempt);

        transport.Verify(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
