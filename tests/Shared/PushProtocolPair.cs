using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Schemata.Core;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Push.CloudEvents;
using Schemata.Push.CloudEvents.Tests;
using Schemata.Push.Foundation;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Commands;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;
using Schemata.Push.StandardWebhooks;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;

internal sealed class PushProtocolPair : IAsyncDisposable
{
    private const string Owner = "users/alice";
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Occurred = Now.AddSeconds(-1);
    private static readonly TimeSpan Delay = TimeSpan.FromMinutes(1);
    private static ReadOnlySpan<byte> Secret => "loopback-test-webhooks-key"u8;
    private static ReadOnlySpan<byte> Payload => "{\"amount\":19}"u8;
    internal static string Credential => "whsec_" + Convert.ToBase64String(Secret);
    private readonly ControllableTime _clock = new(Now);
    private readonly CloudEventHttpPeer _peer;
    private readonly PushHttpHandler _http;
    private readonly ConcurrentQueue<Post> _posts;

    public string StandardAddress => new Uri(_peer.Address, "/standard-webhooks").AbsoluteUri;
    public string CloudAddress => new Uri(_peer.Address, "/cloud-events").AbsoluteUri;

    public void ClearPosts() => _posts.Clear();

    public void AssertNoProtocolRequests() => Assert.Empty(_posts);

    private PushProtocolPair(CloudEventHttpPeer peer, ConcurrentQueue<Post> posts) {
        _peer = peer;
        _posts = posts;
        _http = peer.CreateClient([new(peer.Address, "/cloud-events"), new(peer.Address, "/standard-webhooks")]);
    }

    public static async Task<PushProtocolPair> StartAsync() {
        var posts = new ConcurrentQueue<Post>();
        var peer = await CloudEventHttpPeer.StartAsync(async context => {
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body, context.RequestAborted);
            var request = context.Request;
            posts.Enqueue(new(request.Method, request.Path.ToString(), request.ContentType, body.ToArray(),
                request.Headers["webhook-id"].ToString(), request.Headers["webhook-timestamp"].ToString(),
                request.Headers["webhook-signature"].ToString()));
            context.Response.StatusCode = StatusCodes.Status202Accepted;
        });
        return new(peer, posts);
    }

    public SendPushWireRequest Request(SubscriptionRef[] bindings, string mode, string? topic) => new() {
        Id = "payment-17", Mode = mode, At = mode == "scheduled" ? Now + Delay : null,
        Content = new(PushConstants.Content.Json, PushConstants.MediaTypes.Json, Payload.ToArray()),
        Target = new(Kind: "fixed", Topic: topic, Endpoints: [..bindings]),
        Subject = "payments/payment-17", Source = "/billing", OccurredAt = Occurred,
    };

    public void ConfigureClock(IServiceCollection services) => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));

    public void Configure(IServiceCollection services) {
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        var push = builder.UsePush();
        push.AddCloudEvents().UseHttp();
        push.AddStandardWebhooks().UseSymmetricSigning();
        builder.Invoke(services);
        ConfigureClock(services);
        services.Replace(ServiceDescriptor.Singleton<System.Net.Http.IHttpClientFactory>(new HandlerFactory(_http)));
        services.AddKeyedSingleton<IPushControlPolicy, SubmitPolicy>(StandardWebhookConstants.Provider);
        services.AddKeyedSingleton<IPushControlPolicy, SubmitPolicy>(CloudEventsConstants.Provider);
        services.AddKeyedSingleton<IPushSubscriptionControlPolicy, StandardEnrollmentPolicy>(StandardWebhookConstants.Provider);
        services.AddSchedulingExecution<SchemataJob, SchemataJobExecution>();
        services.AddSchemataSchedulingRepositoryStore();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJobExecution>, NameExecution>());
    }

    public static Task StartSchedulerAsync(IServiceProvider services, CancellationToken ct) {
        var registry = services.GetRequiredService<IScheduledJobRegistry>();
        var options = services.GetRequiredService<IOptions<SchemataSchedulingOptions>>().Value;
        registry.RegisterAll(options.Jobs.Select(job => job.JobType));
        return services.GetRequiredService<DefaultScheduler<SchemataJob, SchemataJobExecution>>().StartAsync(ct);
    }

    public async Task<SubscriptionRef[]> EnrollAsync(IServiceProvider services, CancellationToken ct) {
        await StartSchedulerAsync(services, ct);
        await using var scope = services.CreateAsyncScope();
        var executor = scope.ServiceProvider.GetRequiredService<IRequestExecutor>();
        var cloud = await executor.StartAsync<AddPushSubscriptionRequest, SchemataPushSubscription?>(
            new(Owner, CloudEventsConstants.Provider, "cloud", new() { ["cloudevents.binding"] = "http" },
                new(new(CloudAddress))), scope.ServiceProvider, ct);
        var standard = await executor.StartAsync<AddPushSubscriptionRequest, SchemataPushSubscription?>(
            new(Owner, StandardWebhookConstants.Provider, "standard", Registration: new(new(StandardAddress, new() { ["whsec"] = Credential }))),
            scope.ServiceProvider, ct);
        Assert.NotNull(cloud);
        Assert.NotNull(standard);
        return [new(Assert.IsType<string>(cloud.CanonicalName), cloud.BindingVersion),
                new(Assert.IsType<string>(standard.CanonicalName), standard.BindingVersion)];
    }

    public async Task DispatchAsync(IServiceProvider services, string operation, string mode, string? topic, CancellationToken ct) {
        var pending = await ReadAsync();
        Assert.Equal(ExecutionState.Pending, pending.State);
        Assert.Equal((mode == "scheduled" ? Now + Delay : Now).UtcDateTime, pending.StartTime);
        AssertSafe(Assert.IsType<string>(pending.ArgsJson));
        Assert.Empty(_posts);
        if (mode == "scheduled") _clock.Advance(Delay);
        await services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>().DispatchPendingAsync(ct);
        var completed = await ReadAsync();
        Assert.Equal(1, completed.Attempt);
        Assert.Equal(ExecutionState.Succeeded, completed.State);
        var output = Assert.IsType<string>(completed.Output);
        AssertSafe(output);
        var json = services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        var report = Assert.IsType<PushReport>(JsonSerializer.Deserialize<PushReport>(output, json));
        var cloud = Assert.Single(report.Outcomes, outcome => outcome.Endpoint.Provider == CloudEventsConstants.Provider);
        Assert.Equal(topic is null ? TransportStatus.Rejected : TransportStatus.Accepted, cloud.Result.Status);
        if (topic is null) {
            Assert.Equal("cloudevents.missing_type", cloud.Result.Reason);
            Assert.Null(cloud.Attempt);
        }

        async Task<SchemataJobExecution> ReadAsync() {
            await using var scope = services.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
            var execution = await repository.SingleOrDefaultAsync(q => q.Where(row => row.CanonicalName == operation), ct, new(IgnoreCache: true));
            return Assert.IsType<SchemataJobExecution>(execution);
        }
    }

    public void AssertSafe(string body) {
        Assert.DoesNotContain(Credential, body);
        Assert.DoesNotContain(_peer.Address.Authority, body);
    }

    public void AssertProtocolRequests(string? topic, byte[]? key = null) {
        var posts = _posts.ToArray();
        Assert.All(posts, post => Assert.Equal("POST", post.Method));
        var standard = Assert.Single(posts, post => post.Path == "/standard-webhooks");
        Assert.Equal("payment-17", standard.Id);
        Assert.Equal("application/json", standard.ContentType);
        Assert.Equal(Payload.ToArray(), standard.Body);
        var timestamp = _clock.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        Assert.Equal(timestamp, standard.Timestamp);
        var signed = Encoding.UTF8.GetBytes($"payment-17.{timestamp}.{{\"amount\":19}}");
        Assert.Equal("v1," + Convert.ToBase64String(HMACSHA256.HashData(key is null ? Secret : key, signed)), standard.Signature);
        if (topic is null) {
            Assert.Single(posts);
            return;
        }
        Assert.Equal(2, posts.Length);
        var cloud = Assert.Single(posts, post => post.Path == "/cloud-events");
        Assert.Empty(cloud.Id);
        Assert.Equal(CloudEventsConstants.WireMediaTypes.Json, cloud.ContentType);
        using var document = JsonDocument.Parse(cloud.Body);
        var root = document.RootElement;
        Assert.Equal("payment-17", root.GetProperty("id").GetString());
        Assert.Equal("/billing", root.GetProperty("source").GetString());
        Assert.Equal(topic, root.GetProperty("type").GetString());
        Assert.Equal("payments/payment-17", root.GetProperty("subject").GetString());
        Assert.Equal(Occurred, root.GetProperty("time").GetDateTimeOffset());
        Assert.Equal(19, root.GetProperty("data").GetProperty("amount").GetInt32());
    }

    public async ValueTask DisposeAsync() {
        _http.Dispose();
        await _peer.DisposeAsync();
    }

    private sealed class HandlerFactory(System.Net.Http.HttpMessageHandler handler) : System.Net.Http.IHttpClientFactory
    {
        public System.Net.Http.HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private sealed record Post(string Method, string Path, string? ContentType, byte[] Body, string Id, string Timestamp, string Signature);

    private sealed class SubmitPolicy : IPushControlPolicy
    {
        public ValueTask AuthorizeAsync(ClaimsPrincipal? principal, SendPushRequest request, CancellationToken ct = default) {
            if (principal?.Identity?.IsAuthenticated != true) throw new Schemata.Abstractions.Exceptions.UnauthenticatedException();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StandardEnrollmentPolicy : IPushSubscriptionControlPolicy
    {
        public ValueTask AuthorizeCreateAsync(ClaimsPrincipal? principal, string owner, string providerKey,
            IReadOnlyDictionary<string, string?>? metadata, CancellationToken ct = default) {
            if (new DefaultPushOwnerResolver().Resolve(principal) != Owner || owner != Owner || providerKey != "standard"
             || metadata is { Count: > 0 }) throw new Schemata.Abstractions.Exceptions.PermissionDeniedException();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class NameExecution : IRepositoryAddAdvisor<SchemataJobExecution>
    {
        public int Order => 0;

        public Task<Schemata.Abstractions.Advisors.AdviseResult> AdviseAsync(
            Schemata.Abstractions.Advisors.AdviceContext context, IRepository<SchemataJobExecution> repository,
            SchemataJobExecution execution, MutationOptions options, CancellationToken ct = default
        ) {
            execution.Name ??= "push-wire-execution";
            return Task.FromResult(Schemata.Abstractions.Advisors.AdviseResult.Continue);
        }
    }
}
