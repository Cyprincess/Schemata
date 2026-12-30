using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Push.Foundation;
using Schemata.Push.Foundation.Jobs;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.StandardWebhooks.Tests;
using Schemata.Push.Tests.Fixtures;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Push.StandardWebhooks.Integration.Tests;

public sealed class StandardWebhookFanOutShould
{
    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Fan_Out_Per_Target_And_Schedule_Single_Target_Retry_Only_For_Confirmed_Transient_Failure() {
        var clock = new FixedWebhookTime(WebhookVectors.When);
        var bAttempts = 0;
        var requests = new ConcurrentQueue<(string Path, string Timestamp, string Signature, byte[] Body)>();
        await using var server = await WebhookResponseServer.StartAsync(async context => {
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body, context.RequestAborted);
            var path = context.Request.Path.ToString();
            requests.Enqueue((path, context.Request.Headers["webhook-timestamp"].ToString(),
                context.Request.Headers["webhook-signature"].ToString(), body.ToArray()));
            context.Response.StatusCode = path switch {
                "/b" when Interlocked.Increment(ref bAttempts) == 1 => StatusCodes.Status503ServiceUnavailable,
                "/c" => StatusCodes.Status410Gone,
                _ => StatusCodes.Status204NoContent,
            };
        });
        using var http = server.CreateClient(default, "a", "b", "c", "d");
        Task<PushEndpoint> EnrollReceiverAsync(ManagedPushHost host, string key) =>
            host.EnrollAsync(StandardWebhookConstants.Provider, "ep_" + key, new Uri(server.Address, key).OriginalString,
                credentials: new() { ["whsec"] = WebhookVectors.Secret }, topics: ["orders"]);

        var triggered = new List<(JobContext Context, SchemataJobExecution Execution)>();
        var seq       = 0;
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        scheduler.Setup(s => s.TriggerAsync<PushDispatchJob>(It.IsAny<JobContext>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync((JobContext ctx, AdviceContext _, CancellationToken _) => {
                     var exec = new SchemataJobExecution {
                         Uid           = Guid.NewGuid(),
                         Name          = $"exec-{++seq}",
                         CanonicalName = $"operations/exec-{seq}",
                         JobKey        = PushDispatchJob.JobKey,
                         ArgsJson      = ctx.ArgsJson,
                         State         = ExecutionState.Pending,
                         StartTime     = ctx.StartTime ?? clock.GetUtcNow().UtcDateTime,
                     };
                     triggered.Add((ctx, exec));
                     return exec;
                 });

        await using var app = await ManagedPushHost.StartAsync(schema => {
            schema.UsePush().UseDeliveryBackoff(new PushBackoff(3, TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1)))
                .AddStandardWebhooks().UseSymmetricSigning().UseRecommendedJson();
        }, services => {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton(ManagedPushHost.HttpFactory(http));
            services.AddSingleton(scheduler.Object);
            services.AddSingleton<IPushSubscriptionMembershipPolicy, AllowMembership>();
        });
        var epA = await EnrollReceiverAsync(app, "a");
        var epB = await EnrollReceiverAsync(app, "b");
        var epC = await EnrollReceiverAsync(app, "c");
        var jsonOptions = app.Services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;

        // 1. Enqueue initial notification through public IPushService.
        PushAccepted accepted;
        using (var scope = app.Services.CreateScope()) {
            var push = scope.ServiceProvider.GetRequiredService<IPushService>();
            accepted = Assert.IsType<PushAccepted>(await push.EnqueueAsync(new PushNotification(
                "msg_fanout_1",
                PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, "{\"ok\":1}"u8),
                new TopicTarget("orders"),
                new PushOptions { TimeToLive = TimeSpan.FromHours(1) }, OccurredAt: WebhookVectors.When)));
        }

        Assert.Single(triggered);
        Assert.Empty(requests);
        var initialRun = new SchemataJobExecution {
            Uid           = triggered[0].Execution.Uid,
            CanonicalName = accepted.Operation.CanonicalName,
            JobKey        = PushDispatchJob.JobKey,
            ArgsJson      = triggered[0].Context.ArgsJson,
            State         = ExecutionState.Running,
            Attempt       = 1,
        };

        using (var scope = app.Services.CreateScope()) {
            await new PushDispatchJob().ExecuteAsync(
                new JobContext {
                    JobKey    = PushDispatchJob.JobKey,
                    Subject   = triggered[0].Context.Subject,
                    ArgsJson  = triggered[0].Context.ArgsJson,
                    Execution = initialRun,
                },
                new AdviceContext(scope.ServiceProvider),
                CancellationToken.None);
        }

        var report1 = JsonSerializer.Deserialize<PushReport>(initialRun.Output!, jsonOptions)!;
        Assert.Equal(PushSummary.PartialFailure, report1.Summary);
        Assert.Equal(3, report1.Outcomes.Length);

        var outA = report1.Outcomes.Single(o => o.Endpoint == epA);
        var outB = report1.Outcomes.Single(o => o.Endpoint == epB);
        var outC = report1.Outcomes.Single(o => o.Endpoint == epC);
        Assert.Equal(TransportStatus.Accepted, outA.Result.Status);
        Assert.Null(outA.Retry);
        Assert.Equal(TransportStatus.TransientFailure, outB.Result.Status);
        Assert.NotNull(outB.Retry);
        Assert.Equal(TransportStatus.Revoked, outC.Result.Status);
        Assert.Null(outC.Retry);
        await using (var scope = app.Services.CreateAsyncScope()) {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<ISubscriptionTargets>().FindAsync(epC));
        }
        Assert.Equal(2, triggered.Count);

        // Only the original transient binding can be retried, even after another endpoint joins.
        await EnrollReceiverAsync(app, "d");

        var retryExec = new SchemataJobExecution {
            Uid           = triggered[1].Execution.Uid,
            CanonicalName = triggered[1].Execution.CanonicalName,
            JobKey        = PushDispatchJob.JobKey,
            ArgsJson      = triggered[1].Context.ArgsJson,
            State         = ExecutionState.Running,
            Attempt       = 1, // First claim of the separate retry execution row!
        };
        var delay = Assert.IsType<DateTime>(triggered[1].Context.StartTime) - WebhookVectors.When.UtcDateTime;
        Assert.InRange(delay, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        clock.Advance(delay);
        using (var scope = app.Services.CreateScope()) {
            await new PushDispatchJob().ExecuteAsync(
                new JobContext {
                    JobKey    = PushDispatchJob.JobKey,
                    ArgsJson  = triggered[1].Context.ArgsJson,
                    Execution = retryExec,
                },
                new AdviceContext(scope.ServiceProvider),
                CancellationToken.None);
        }

        var report2  = JsonSerializer.Deserialize<PushReport>(retryExec.Output!, jsonOptions)!;
        var retryOut = Assert.Single(report2.Outcomes);
        Assert.Equal(epB, retryOut.Endpoint);
        Assert.Equal(2, retryOut.Attempt);
        Assert.Equal(TransportStatus.Accepted, retryOut.Result.Status);
        var posts = requests.ToArray();
        Assert.Equal(new[] { "/a", "/b", "/c" }, posts.Take(3).Select(call => call.Path).Order(StringComparer.Ordinal));
        Assert.Equal("/b", posts[3].Path);
        Assert.Equal(4, posts.Length);
        var secret = Convert.FromBase64String(WebhookVectors.Secret["whsec_".Length..]);
        Assert.All(posts, call => {
            using var payload = JsonDocument.Parse(call.Body);
            Assert.Equal("orders", payload.RootElement.GetProperty("type").GetString());
            Assert.Equal(1, payload.RootElement.GetProperty("data").GetProperty("ok").GetInt32());
            var input = Encoding.UTF8.GetBytes($"msg_fanout_1.{call.Timestamp}.").Concat(call.Body).ToArray();
            Assert.Equal("v1," + Convert.ToBase64String(HMACSHA256.HashData(secret, input)), call.Signature);
        });
        var firstB = Assert.Single(posts.Take(3), call => call.Path == "/b");
        Assert.Equal(firstB.Body, posts[3].Body);
        Assert.NotEqual(firstB.Signature, posts[3].Signature);
        Assert.Equal(2, triggered.Count);
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Report_Unknown_Without_Retry_And_Honor_Preflight_RateLimit_Without_Sending_Or_Scheduling() {
        var clock = new FixedWebhookTime(WebhookVectors.When);
        var waitUntil = clock.GetUtcNow().AddMinutes(5);
        var postedHosts = new List<string>();
        var http = ManagedPushHost.HttpFactory((msg, _) => {
            postedHosts.Add(msg.RequestUri!.Host);
            if (msg.RequestUri.Host == "b.example.test") {
                return Task.FromException<HttpResponseMessage>(new TaskCanceledException("timeout after possible write"));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });

        var triggered = new List<JobContext>();
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        scheduler.Setup(s => s.TriggerAsync<PushDispatchJob>(It.IsAny<JobContext>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync((JobContext ctx, AdviceContext _, CancellationToken _) => {
                     triggered.Add(ctx);
                     return new SchemataJobExecution {
                         Uid           = Guid.NewGuid(),
                         Name          = $"exec-{triggered.Count}",
                         CanonicalName = $"operations/exec-{triggered.Count}",
                         JobKey        = PushDispatchJob.JobKey,
                         ArgsJson      = ctx.ArgsJson,
                         State         = ExecutionState.Pending,
                         StartTime     = ctx.StartTime ?? clock.GetUtcNow().UtcDateTime,
                     };
                 });

        await using var app = await ManagedPushHost.StartAsync(schema => {
            schema.UsePush().UseDeliveryBackoff(new PushBackoff(3, TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1)))
                .AddStandardWebhooks().UseSymmetricSigning().UseRecommendedJson();
        }, services => {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton(http);
            services.AddSingleton(scheduler.Object);
            services.AddSingleton<IPushSubscriptionMembershipPolicy, AllowMembership>();
        });
        var epB = await EnrollAsync(app, "b");
        var epC = await EnrollAsync(app, "c");
        var epRL = await EnrollAsync(app, "rl");
        await using (var scope = app.Services.CreateAsyncScope()) {
            var services = scope.ServiceProvider;
            var row = await services.GetRequiredService<ISubscriptionTargets>().FindAsync(epRL);
            Assert.NotNull(row);
            await services.GetRequiredService<IPushSubscriptionManager>().UpdateStateAsync("users/alice", epRL.Reference,
                epRL.Version, row.Timestamp, JsonSerializer.Serialize(new PushBindingState(NotBefore: waitUntil)));
        }
        var jsonOptions = app.Services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;

        using (var scope = app.Services.CreateScope()) {
            var push = scope.ServiceProvider.GetRequiredService<IPushService>();
            await push.EnqueueAsync(new PushNotification(
                "msg_unknown_rl",
                PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, "{\"ok\":1}"u8),
                new TopicTarget("orders"),
                new PushOptions { TimeToLive = TimeSpan.FromHours(1) }, OccurredAt: WebhookVectors.When));
        }

        Assert.Single(triggered);
        var exec = new SchemataJobExecution {
            Uid      = Guid.NewGuid(),
            JobKey   = PushDispatchJob.JobKey,
            ArgsJson = triggered[0].ArgsJson,
            State    = ExecutionState.Running,
            Attempt  = 1,
        };
        using (var scope = app.Services.CreateScope()) {
            await new PushDispatchJob().ExecuteAsync(
                new JobContext { JobKey = PushDispatchJob.JobKey, ArgsJson = triggered[0].ArgsJson, Execution = exec },
                new AdviceContext(scope.ServiceProvider),
                CancellationToken.None);
        }

        var report = JsonSerializer.Deserialize<PushReport>(exec.Output!, jsonOptions)!;
        Assert.Equal(PushSummary.Unknown, report.Summary);

        var outB  = report.Outcomes.Single(o => o.Endpoint == epB);
        var outC  = report.Outcomes.Single(o => o.Endpoint == epC);
        var outRL = report.Outcomes.Single(o => o.Endpoint == epRL);

        Assert.Equal(TransportStatus.Unknown, outB.Result.Status);
        Assert.Equal(1, outB.Attempt);
        Assert.Null(outB.Retry);

        Assert.Equal(TransportStatus.Accepted, outC.Result.Status);
        Assert.Equal(1, outC.Attempt);

        Assert.Equal(TransportStatus.TransientFailure, outRL.Result.Status);
        Assert.Equal(waitUntil, outRL.Result.RetryAt);
        Assert.Null(outRL.Attempt);
        Assert.Null(outRL.StartedAt);
        Assert.Null(outRL.Retry);

        Assert.Equal(new[] { "b.example.test", "c.example.test" }, postedHosts.Order(StringComparer.Ordinal));
        Assert.Single(triggered); // Zero follow-up retry jobs submitted!
    }

    private static Task<PushEndpoint> EnrollAsync(ManagedPushHost app, string key) =>
        app.EnrollAsync(StandardWebhookConstants.Provider, "ep_" + key, $"https://{key}.example.test/hooks",
            credentials: new() { ["whsec"] = WebhookVectors.Secret }, topics: ["orders"]);

    private sealed class AllowMembership : IPushSubscriptionMembershipPolicy
    {
        public ValueTask AuthorizeJoinAsync(ClaimsPrincipal? principal, string owner, string provider,
            IReadOnlyList<string> channels, IReadOnlyList<string> topics, CancellationToken ct = default) => ValueTask.CompletedTask;
    }
}
