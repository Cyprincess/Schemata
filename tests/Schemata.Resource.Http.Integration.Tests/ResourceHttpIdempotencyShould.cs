using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ProtoBuf.Grpc.Client;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Core.Building;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Resource.Foundation;
using Schemata.Resource.Grpc;
using Schemata.Resource.Grpc.Integration.Tests.Fixtures;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Resource.Http.Integration.Tests.Fixtures;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Advisors;
using Schemata.Transport.Grpc;
using Xunit;

namespace Schemata.Resource.Http.Integration.Tests;

[Trait("Category", "Integration")]
public class ResourceHttpIdempotencyShould : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public ResourceHttpIdempotencyShould(WebAppFactory factory) { _factory = factory; }

    [Fact]
    public async Task Post_DuplicateRequestId_CreatesOneOrder_AndReturnsTheFirstResponse() {
        var client    = _factory.CreateClient();
        var requestId = Guid.NewGuid().ToString();
        var note      = $"seq-{requestId}";

        var first  = await PostOrderAsync(client, note, requestId);
        var second = await PostOrderAsync(client, note, requestId.ToUpperInvariant());

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        var firstName  = await ReadNameAsync(first);
        var secondName = await ReadNameAsync(second);
        Assert.Equal(firstName, secondName);

        var listed = await ListOrdersAsync(client, note);
        Assert.Single(listed);
    }

    [Fact]
    public async Task Post_ConcurrentDuplicates_ResolveToASingleMutation() {
        var client    = _factory.CreateClient();
        var requestId = Guid.NewGuid().ToString();
        var note      = $"conc-{requestId}";

        var responses = await Task.WhenAll(Enumerable.Range(0, 4)
                                                     .Select(_ => PostOrderAsync(client, note, requestId)));

        foreach (var response in responses) {
            Assert.True(HttpStatusCode.Created == response.StatusCode,
                $"status={response.StatusCode} body={await response.Content.ReadAsStringAsync()}");
        }

        var names = await Task.WhenAll(responses.Select(ReadNameAsync));
        Assert.Single(names.Distinct());

        var listed = await ListOrdersAsync(client, note);
        Assert.Single(listed);
    }

    [Fact]
    public async Task Post_SameRequestIdWithDifferentBody_FailsValidation() {
        var client    = _factory.CreateClient();
        var requestId = Guid.NewGuid().ToString();

        var created = await PostOrderAsync(client, $"first-{requestId}", requestId);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var replay = await PostOrderAsync(client, $"changed-{requestId}", requestId.ToUpperInvariant());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, replay.StatusCode);
        var body = await replay.Content.ReadFromJsonAsync<JsonElement>();
        var violation = Assert.Single(body.GetProperty("error").GetProperty("details").EnumerateArray()
                                          .Where(d => d.TryGetProperty("field_violations", out _))
                                          .SelectMany(d => d.GetProperty("field_violations").EnumerateArray()));
        Assert.Equal("request_id", violation.GetProperty("field").GetString());
        Assert.Equal("REQUEST_ID_PAYLOAD_MISMATCH", violation.GetProperty("reason").GetString());

        var listed = await ListOrdersAsync(client, $"changed-{requestId}");
        Assert.Empty(listed);
    }

    [Fact]
    public async Task Post_ReplayAfterRetentionExpiry_ExecutesFresh() {
        var clock = new ControllableTime(new(2026, 9, 2, 10, 0, 0, TimeSpan.Zero));
        var retention = TimeSpan.FromMilliseconds(500);
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(services => {
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
            services.PostConfigure<SchemataResourceOptions>(options => options.IdempotencyRetention = retention);
        }));
        using var client    = factory.CreateClient();
        var       requestId = Guid.NewGuid().ToString();
        var       note      = $"exp-{requestId}";

        using var first = await PostOrderAsync(client, note, requestId);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var firstName = await ReadNameAsync(first);

        clock.Advance(retention - TimeSpan.FromMilliseconds(1));
        using var retained = await PostOrderAsync(client, note, requestId);
        Assert.Equal(HttpStatusCode.Created, retained.StatusCode);
        Assert.Equal(firstName, await ReadNameAsync(retained));

        clock.Advance(TimeSpan.FromMilliseconds(2));

        using var replay = await PostOrderAsync(client, note, requestId);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);

        var replayName = await ReadNameAsync(replay);
        Assert.NotEqual(firstName, replayName);

        var listed = await ListOrdersAsync(client, note);
        Assert.Equal(2, listed.Length);
    }

    [Fact]
    public async Task Post_SameRequestIdAcrossTenants_ExecutesIndependently() {
        var client    = _factory.CreateClient();
        var requestId = Guid.NewGuid().ToString();
        var noteA     = $"tenant-a-{requestId}";
        var noteB     = $"tenant-b-{requestId}";

        var first  = await PostOrderAsync(client, noteA, requestId, Guid.NewGuid());
        var second = await PostOrderAsync(client, noteB, requestId, Guid.NewGuid());

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        var firstName  = await ReadNameAsync(first);
        var secondName = await ReadNameAsync(second);
        Assert.NotEqual(firstName, secondName);

        Assert.Single(await ListOrdersAsync(client, noteA));
        Assert.Single(await ListOrdersAsync(client, noteB));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Http_And_Grpc_Share_Uuid_Replay_And_Payload_Conflict(bool grpcFirst) {
        using var host = _factory.WithWebHostBuilder(builder => builder.UseSetting("IdempotencyGrpc", "true"));
        using var http = host.CreateClient();
        using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        var grpc = channel.CreateGrpcService<IResourceService<IdempotentOrder, IdempotentOrderRequest, IdempotentOrder, IdempotentOrder>>(
            ResourceTestClients.Create(host.Services));
        const string lower = "9b801be2-147d-43ba-93de-9ad72fd05e3a";
        const string upper = "9B801BE2-147D-43BA-93DE-9AD72FD05E3A";
        var note = $"cross-{Guid.NewGuid():n}";

        var first = grpcFirst ? await grpc.CreateAsync(new() { Note = note, RequestId = upper }) : null;
        using var response = await PostOrderAsync(http, note, lower);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var replay = first ?? await grpc.CreateAsync(new() { Note = note, RequestId = upper });
        Assert.Equal(await ReadNameAsync(response), replay?.CanonicalName);
        Assert.Single(await ListOrdersAsync(http, note));

        if (grpcFirst) {
            using var changed = await PostOrderAsync(http, note + "-changed", lower);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, changed.StatusCode);
        } else {
            var changed = await Assert.ThrowsAsync<RpcException>(() =>
                grpc.CreateAsync(new() { Note = note + "-changed", RequestId = upper }).AsTask());
            Assert.Equal(StatusCode.InvalidArgument, changed.StatusCode);
        }
        Assert.Empty(await ListOrdersAsync(http, note + "-changed"));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("opaque-ID", "opaque-id")]
    public async Task Absent_And_Distinct_Opaque_Ids_Do_Not_Replay(string? firstId, string? otherId) {
        using var client = _factory.CreateClient();
        var note = $"opaque-{Guid.NewGuid():n}";
        using var first = await PostOrderAsync(client, note, firstId);
        using var other = await PostOrderAsync(client, note, otherId);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, other.StatusCode);
        Assert.NotEqual(await ReadNameAsync(first), await ReadNameAsync(other));
        Assert.Equal(2, (await ListOrdersAsync(client, note)).Length);
    }

    [Theory]
    [InlineData("excess length")]
    [InlineData("non-ASCII")]
    [InlineData("control character")]
    public async Task Reject_Ids_Outside_The_Printable_Ascii_Boundary(string input) {
        var id = input switch {
            "excess length" => "1234567890123456789012345678901234567",
            "non-ASCII" => "mémoire",
            _ => "line\nbreak",
        };
        using var client = _factory.CreateClient();
        var note = $"invalid-{Guid.NewGuid():n}";
        using var response = await PostOrderAsync(client, note, id);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var violation = Assert.Single(body.GetProperty("error").GetProperty("details").EnumerateArray()
                                          .Where(detail => detail.TryGetProperty("field_violations", out _))
                                          .SelectMany(detail => detail.GetProperty("field_violations").EnumerateArray()));
        Assert.Equal("request_id", violation.GetProperty("field").GetString());
        Assert.Equal("INVALID_REQUEST_ID", violation.GetProperty("reason").GetString());
        Assert.Empty(await ListOrdersAsync(client, note));
    }

    [Theory]
    [InlineData(ResourceDispatchMode.Default)]
    [InlineData(ResourceDispatchMode.RabbitMqAfter)]
    public async Task Publish_Replays_Success_But_Rejects_A_New_Transition_On_Both_Transports(ResourceDispatchMode mode) {
        var host = new ResourceDispatchFactory(mode,
            settings: new Dictionary<string, string?> { [WebAppFactory.CoursePublicationSetting] = "true" });
        await host.RunAsync(async unusedToken => {
            using var http = host.CreateClient();
            using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
            var model = host.Services.GetRequiredService<ResourceGrpcModel>().Model;
            var publish = new Method<PublishCourseRequest, CourseDetail>(
                MethodType.Unary, GrpcResourceNaming.ServiceFullName(typeof(Course)),
                GrpcResourceNaming.CustomMethodName(ResourceNameDescriptor.ForType<Course>(), "publish"),
                GrpcMarshallers.Create<PublishCourseRequest>(model), GrpcMarshallers.Create<CourseDetail>(model));

            var name = await CreateDraftAsync(http, "Resource design");
            var draft = await ReadCourseAsync(host.ExecutionServices, name);
            Assert.Equal(CoursePublicationState.Draft, draft.State);
            var json = await http.GetFromJsonAsync<JsonElement>($"/v1/{name}");
            var draftTag = json.GetProperty("etag").GetString();
            Assert.False(string.IsNullOrWhiteSpace(draftTag));

            var path = $"/v1/{name}:publish";
            var before = host.Broker?.Requests.Count;
            var input = new { request_id = Guid.NewGuid().ToString(), etag = draftTag };
            using var first = await http.PostAsJsonAsync(path, input);
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            var detail = await first.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(name, detail.GetProperty("name").GetString());
            Assert.Equal("published", detail.GetProperty("state").GetString());

            var published = await ReadCourseAsync(host.ExecutionServices, name);
            Assert.Equal(draft.Uid, published.Uid);
            Assert.Equal(CoursePublicationState.Published, published.State);
            Assert.NotEqual(draft.Timestamp, published.Timestamp);

            using var replay = await http.PostAsJsonAsync(path, input);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            var replayed = await replay.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(name, replayed.GetProperty("name").GetString());
            Assert.Equal("published", replayed.GetProperty("state").GetString());

            using var stale = await http.PostAsJsonAsync(path, new { request_id = Guid.NewGuid().ToString(), etag = draftTag });
            await AssertHttpErrorAsync(stale, HttpStatusCode.Conflict, "ABORTED", "CONCURRENCY_MISMATCH");
            using var staleGrpc = channel.CreateCallInvoker().AsyncUnaryCall(publish, null, new(), new() {
                CanonicalName = name, EntityTag = draftTag, RequestId = Guid.NewGuid().ToString(),
            });
            await AssertGrpcErrorAsync(staleGrpc, StatusCode.Aborted, "CONCURRENCY_MISMATCH");

            using var rejected = await http.PostAsJsonAsync(path, new { request_id = Guid.NewGuid().ToString() });
            await AssertHttpErrorAsync(rejected, HttpStatusCode.BadRequest, "FAILED_PRECONDITION", "COURSE_NOT_DRAFT");
            using var rejectedGrpc = channel.CreateCallInvoker().AsyncUnaryCall(publish, null, new(), new() {
                CanonicalName = name, RequestId = Guid.NewGuid().ToString(),
            });
            await AssertGrpcErrorAsync(rejectedGrpc, StatusCode.FailedPrecondition, "COURSE_NOT_DRAFT");

            if (before is { } count) Assert.Equal(count + 6, host.Broker!.Requests.Count);
            var after = await ReadCourseAsync(host.ExecutionServices, name);
            Assert.Equal(published.Uid, after.Uid);
            Assert.Equal(CoursePublicationState.Published, after.State);
            Assert.Equal(published.Timestamp, after.Timestamp);
        });
    }

    [Theory]
    [InlineData(ResourceDispatchMode.Default)]
    [InlineData(ResourceDispatchMode.RabbitMqAfter)]
    public async Task Publish_When_The_Repository_Vetoes_The_Write_Keeps_The_Draft(ResourceDispatchMode mode) {
        var host = new ResourceDispatchFactory(mode,
            settings: new Dictionary<string, string?> { [WebAppFactory.CoursePublicationSetting] = "true" });
        await host.RunAsync(async unusedToken => {
            using var http = host.CreateClient();
            var name = await CreateDraftAsync(http, VetoCoursePublication.BlockedTitle);
            var draft = await ReadCourseAsync(host.ExecutionServices, name);
            Assert.Equal(CoursePublicationState.Draft, draft.State);

            var before = host.Broker?.Requests.Count;
            using var rejected = await http.PostAsync($"/v1/{name}:publish",
                new StringContent("{}", Encoding.UTF8, "application/json"));
            await AssertHttpErrorAsync(rejected, HttpStatusCode.PreconditionFailed, "FAILED_PRECONDITION", "COURSE_NOT_PUBLISHED");
            if (before is { } count) Assert.Equal(count + 1, host.Broker!.Requests.Count);

            var after = await ReadCourseAsync(host.ExecutionServices, name);
            Assert.Equal(draft.Uid, after.Uid);
            Assert.Equal(CoursePublicationState.Draft, after.State);
            Assert.Equal(draft.Timestamp, after.Timestamp);
        });
    }

    private static async Task<string> CreateDraftAsync(HttpClient client, string title) {
        using var response = await client.PostAsJsonAsync("/v1/courses", new { title, credits = 3 });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await ReadNameAsync(response);
    }

    private static async Task<Course> ReadCourseAsync(IServiceProvider services, string name) {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        var row = await db.Courses.AsNoTracking().SingleAsync();
        Assert.Equal(name, row.CanonicalName);
        return row;
    }

    private static async Task AssertHttpErrorAsync(HttpResponseMessage response, HttpStatusCode code, string status, string reason) {
        Assert.Equal(code, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var error = body.GetProperty("error");
        Assert.Equal((int)code, error.GetProperty("code").GetInt32());
        Assert.Equal(status, error.GetProperty("status").GetString());
        var info = Assert.Single(error.GetProperty("details").EnumerateArray(),
            detail => detail.GetProperty("@type").GetString() == "type.googleapis.com/google.rpc.ErrorInfo");
        Assert.Equal(reason, info.GetProperty("reason").GetString());
    }

    private static async Task AssertGrpcErrorAsync(AsyncUnaryCall<CourseDetail> call, StatusCode code, string reason) {
        var error = await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);
        Assert.Equal(code, error.StatusCode);
        var status = Google.Rpc.Status.Parser.ParseFrom(error.Trailers.GetValueBytes("grpc-status-details-bin"));
        Assert.Equal((int)code, status.Code);
        var info = Assert.Single(status.Details, detail => detail.Is(Google.Rpc.ErrorInfo.Descriptor));
        Assert.Equal(reason, info.Unpack<Google.Rpc.ErrorInfo>().Reason);
    }

    [Theory]
    [InlineData(ResourceDispatchMode.RabbitMqAfter)]
    public async Task Lost_Reply_After_Commit_Replays_Once_And_Checks_Authorization_Across_Hosts(ResourceDispatchMode dispatchMode) {
        var now       = new DateTimeOffset(2026, 9, 2, 10, 0, 0, TimeSpan.Zero);
        var clock     = new ControllableTime(now);
        var allowRead = true;

        var factory = new ResourceDispatchFactory(
            dispatchMode,
            clientConfigure: services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)),
            workerConfigure: services => {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
                services.AddKeyedSingleton<IResourceTargetPolicy>(typeof(IdempotentOrder), new AllowOrderTargetPolicy());
                services.Replace(ServiceDescriptor.Singleton<IAccessProvider<IdempotentOrder, IdempotentOrderRequest>>(
                    new ToggleableOrderAccess(() => allowRead)));
                services.Replace(ServiceDescriptor.Singleton<IAccessProvider<IdempotentOrder, ListRequest>>(
                    new AllowListOrderAccess()));
            },
            rabbitOptions: o => o.RequestTimeoutMs = 2_000,
            settings: new Dictionary<string, string?> { ["IdempotencyAuth"] = "true" },
            autoForward: false);
        await factory.RunAsync(async ct => {

            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Test-Auth", "valid");
            client.DefaultRequestHeaders.Add("X-Test-Subject", "users/alice");

            var requestId = Guid.NewGuid().ToString();
            var note      = $"lost-reply-{requestId}";
            var broker    = factory.Broker!;

            // 1. First create commits on worker, then drop ONLY its reply and advance clock -> HTTP failure.
            var firstTask = PostOrderAsync(client, note, requestId, ct: ct);

            using var stepCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await broker.DeliverAsync(stepCts.Token);
            _ = await broker.DropNextReplyAsync(stepCts.Token);

            // Confirm the actual write exists on the worker before client times out.
            string persistedName;
            using (var checkScope = factory.ExecutionServices.CreateScope()) {
                var orders = await checkScope.ServiceProvider.GetRequiredService<IRepository<IdempotentOrder>>()
                                             .ListAsync<IdempotentOrder>(q => q.Where(x => x.Note == note), ct)
                                             .ToListAsync(ct);
                var written = Assert.Single(orders);
                persistedName = written.CanonicalName!;
            }

            clock.Advance(TimeSpan.FromSeconds(3));
            using var firstResp = await firstTask;
            Assert.Equal(HttpStatusCode.InternalServerError, firstResp.StatusCode);
            var firstTag = Assert.Single(broker.Requests).DeliveryTag;
            Assert.Equal(firstTag, await broker.WaitForAckAsync(firstTag, BrokerPair.Timeout, ct));

            // 2. Restore reply forwarding and replay with the same request_id -> 201 reused, still 1 row.
            broker.AutoForward = true;
            using var replay = await PostOrderAsync(client, note, requestId, ct: ct);
            Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
            Assert.Equal(persistedName, await ReadNameAsync(replay));
            var replayTag = Assert.Single(broker.Requests, frame => frame.DeliveryTag != firstTag).DeliveryTag;
            Assert.Equal(replayTag, await broker.WaitForAckAsync(replayTag, BrokerPair.Timeout, ct));
            Assert.Single(await ListOrdersAsync(client, note));

            // 3. Revoke read/instance permission and retry -> cached result MUST NOT be disclosed!
            allowRead = false;
            using var denied = await PostOrderAsync(client, note, requestId, ct: ct);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            var deniedBody = await denied.Content.ReadAsStringAsync();
            Assert.DoesNotContain(note, deniedBody, StringComparison.Ordinal);
            using var deniedDoc = JsonDocument.Parse(deniedBody);
            Assert.True(deniedDoc.RootElement.TryGetProperty("error", out _));
            Assert.False(deniedDoc.RootElement.TryGetProperty("note", out _));
            Assert.False(deniedDoc.RootElement.TryGetProperty("uid", out _));
        });
    }

    [Theory]
    [InlineData(ResourceDispatchMode.Default)]
    [InlineData(ResourceDispatchMode.RabbitMqAfter)]
    public async Task Unknown_Transaction_Outcome_Retains_Reservation_Without_Fabricating_Completed_Response(
        ResourceDispatchMode dispatchMode
    ) {
        var failCommitAck = true;
        var interceptor   = new LostCommitAckInterceptor(() => failCommitAck);
        var dbCs          = $"Data Source=resource-unknown-{Guid.NewGuid():n};Mode=Memory;Cache=Shared;Default Timeout=30";
        using var keepDb  = new Microsoft.Data.Sqlite.SqliteConnection(dbCs);
        keepDb.Open();

        var factory = new ResourceDispatchFactory(
            dispatchMode,
            workerConfigure: services => {
                services.PostConfigure<SchemataResourceOptions>(o => o.IdempotencyPendingWait = TimeSpan.FromMilliseconds(200));
                services.Replace(ServiceDescriptor.Singleton<IDbContextFactory<TestDbContext>>(
                    new InterceptedDbContextFactory(dbCs, interceptor)));
            });
        await factory.RunAsync(async unusedToken => {

            using (var init = factory.ExecutionServices.CreateScope()) {
                await init.ServiceProvider.GetRequiredService<IDbContextFactory<TestDbContext>>()
                          .CreateDbContext()
                          .Database.EnsureCreatedAsync();
            }

            using var client = factory.CreateClient();
            var requestId    = Guid.NewGuid().ToString();
            var note         = $"unknown-tx-{requestId}";

            // First call commits at SQLite then throws on commit acknowledgement -> unknown outcome, reservation retained.
            using var first = await PostOrderAsync(client, note, requestId);
            Assert.Equal(HttpStatusCode.InternalServerError, first.StatusCode);
            Assert.Equal(1, interceptor.CommitCallbacks);

            // Retry with same request_id -> pending reservation rejects with 409 Conflict without fabricating 201 or repeating write.
            failCommitAck = false;
            using var retry = await PostOrderAsync(client, note, requestId);
            Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
            Assert.Equal(1, interceptor.CommitCallbacks);
            Assert.Single(await ListOrdersAsync(client, note));
        });
    }

    [Theory]
    [InlineData(ResourceDispatchMode.Default)]
    [InlineData(ResourceDispatchMode.RabbitMqAfter)]
    public async Task Inner_Advisor_Denial_Allows_Retry(ResourceDispatchMode dispatchMode) {
        var denyCreate = true;

        var factory = new ResourceDispatchFactory(
            dispatchMode,
            workerConfigure: services => {
                services.AddScoped<IResourceCreateAdvisor<IdempotentOrder, IdempotentOrderRequest, IdempotentOrder>>(
                    _ => new ToggleableCreateDenialAdvisor(() => denyCreate));
            });
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient();
            var requestId = Guid.NewGuid().ToString();
            var note      = $"inner-deny-{requestId}";
            using var denied = await PostOrderAsync(client, note, requestId);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.Empty(await ListOrdersAsync(client, note));

            denyCreate = false;
            using var retried = await PostOrderAsync(client, note, requestId);
            Assert.Equal(HttpStatusCode.Created, retried.StatusCode);
            Assert.Single(await ListOrdersAsync(client, note));
            if (factory.IsRemote) Assert.Equal(4, factory.Broker!.Requests.Count);
        });
    }

    [Theory]
    [InlineData(ResourceDispatchMode.Default)]
    [InlineData(ResourceDispatchMode.RabbitMqAfter)]
    public async Task Create_Preview_Does_Not_Persist_Across_Hosts(ResourceDispatchMode dispatchMode) {
        var factory = new ResourceDispatchFactory(dispatchMode,
            settings: new Dictionary<string, string?> { ["CustomFreshness"] = "true" });
        await factory.RunAsync(async ct => {
            using var client = factory.CreateClient();
            var dryName = $"DryRun{Guid.NewGuid():N}";
            using var dryResp = await client.PostAsync(
                "/v1/students",
                new StringContent($$"""{"full_name":"{{dryName}}","validate_only":true}""", Encoding.UTF8, "application/json"), ct);
            Assert.Equal(HttpStatusCode.OK, dryResp.StatusCode);
            Assert.Null(dryResp.Headers.Location);
            using var dryScope = factory.ExecutionServices.CreateScope();
            var students = dryScope.ServiceProvider.GetRequiredService<IRepository<Student>>();
            Assert.False(await students.AnyAsync(q => q.Where(x => x.FullName == dryName), ct));
            if (factory.IsRemote) Assert.Single(factory.Broker!.Requests);
        });
    }

    [Theory]
    [InlineData(ResourceDispatchMode.Default)]
    [InlineData(ResourceDispatchMode.RabbitMqAfter)]
    public async Task Stale_Etag_Is_Rejected_Without_Writing_Across_Hosts(ResourceDispatchMode dispatchMode) {
        var factory = new ResourceDispatchFactory(dispatchMode,
            workerConfigure: services => services.AddSingleton<IEntityTagProvider, StudentTagProvider>(),
            settings: new Dictionary<string, string?> { ["CustomFreshness"] = "true" });
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient();
            using var createdStudent = await client.PostAsJsonAsync("/v1/students", new { full_name = "first" });
            Assert.Equal(HttpStatusCode.Created, createdStudent.StatusCode);
            var studentPath = $"/v1/{(await createdStudent.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString()}";
            var initial     = await client.GetFromJsonAsync<JsonElement>(studentPath);
            var staleTag    = initial.GetProperty("etag").GetString();
            Assert.Equal("\"first\"", staleTag);

            using var updated = await client.PatchAsJsonAsync(studentPath, new { full_name = "second", update_mask = "full_name", etag = staleTag });
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);

            using var stalePatch = await client.PatchAsJsonAsync(studentPath, new { full_name = "wrong", update_mask = "full_name", etag = staleTag });
            Assert.Equal(HttpStatusCode.Conflict, stalePatch.StatusCode);

            using var staleDelete = await client.DeleteAsync($"{studentPath}?etag={Uri.EscapeDataString(staleTag!)}");
            Assert.Equal(HttpStatusCode.Conflict, staleDelete.StatusCode);

            var current = await client.GetFromJsonAsync<JsonElement>(studentPath);
            Assert.Equal("second", current.GetProperty("full_name").GetString());

            if (factory.IsRemote) Assert.Equal(6, factory.Broker!.Requests.Count);
        });
    }

    private sealed class AllowOrderTargetPolicy : IResourceTargetPolicy
    {
        public Task<AccessDecision> EvaluateAsync(ResourceTarget target, ClaimsPrincipal? principal, CancellationToken ct = default) =>
            Task.FromResult(AccessDecision.Allowed);
    }

    private sealed class AllowListOrderAccess : IAccessProvider<IdempotentOrder, ListRequest>
    {
        public Task<AccessDecision> HasAccessAsync(
            IdempotentOrder?           entity,
            AccessContext<ListRequest> context,
            ClaimsPrincipal?           principal,
            CancellationToken          ct = default
        ) => Task.FromResult(AccessDecision.Allowed);
    }

    private sealed class ToggleableOrderAccess(Func<bool> allowInstance)
        : IAccessProvider<IdempotentOrder, IdempotentOrderRequest>
    {
        public Task<AccessDecision> HasAccessAsync(
            IdempotentOrder?                        entity,
            AccessContext<IdempotentOrderRequest>   context,
            ClaimsPrincipal?                        principal,
            CancellationToken                       ct = default
        ) {
            if (context.Stage == AccessStage.Instance && !allowInstance()) {
                return Task.FromResult(AccessDecision.Denied);
            }

            return Task.FromResult(AccessDecision.Allowed);
        }
    }

    private sealed class ToggleableCreateDenialAdvisor(Func<bool> deny)
        : IResourceCreateAdvisor<IdempotentOrder, IdempotentOrderRequest, IdempotentOrder>
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(
            AdviceContext                                  ctx,
            IdempotentOrderRequest                         request,
            IdempotentOrder                                entity,
            ClaimsPrincipal?                               principal,
            HandledResponse<CreateResultBase<IdempotentOrder>> output,
            CancellationToken                              ct = default
        ) {
            if (deny()) {
                throw new PermissionDeniedException();
            }

            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class LostCommitAckInterceptor(Func<bool> shouldFail) : SaveChangesInterceptor
    {
        public int CommitCallbacks { get; private set; }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int                           result,
            CancellationToken             cancellationToken = default
        ) {
            CommitCallbacks++;
            return shouldFail()
                ? ValueTask.FromException<int>(new InvalidOperationException("Commit acknowledgement lost."))
                : ValueTask.FromResult(result);
        }
    }

    private sealed class InterceptedDbContextFactory(string connectionString, IInterceptor interceptor)
        : IDbContextFactory<TestDbContext>
    {
        public TestDbContext CreateDbContext() {
            var builder = new DbContextOptionsBuilder<TestDbContext>()
                .UseSqlite(connectionString)
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>()
                .AddInterceptors(interceptor);
            return new TestDbContext(builder.Options);
        }
    }

    private sealed class StudentTagProvider : IEntityTagProvider
    {
        public string? GetEntityTag<TEntity, TDetail>(TDetail? detail, AdviceContext ctx)
            where TEntity : class, ICanonicalName
            where TDetail : class, ICanonicalName =>
            detail is Student student ? $"\"{student.FullName}\"" : null;
    }

    private static async Task<HttpResponseMessage> PostOrderAsync(HttpClient client, string note, string? requestId,
        Guid? tenant = null, CancellationToken ct = default) {
        var json = JsonSerializer.Serialize(new { note, request_id = requestId });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/idempotentOrders") {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        if (tenant is not null) {
            request.Headers.Add("X-Test-Tenant", tenant.Value.ToString());
        }

        return await client.SendAsync(request, ct);
    }

    private static async Task<string> ReadNameAsync(HttpResponseMessage response) {
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("name").GetString()!;
    }

    private static async Task<JsonElement[]> ListOrdersAsync(HttpClient client, string note) {
        var response = await client.GetAsync("/v1/idempotentOrders?filter=" + Uri.EscapeDataString($"note=\"{note}\""));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("idempotent_orders").EnumerateArray().ToArray();
    }
}
