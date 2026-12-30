using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Quota.Http.Integration.Tests.Fixtures;
using Schemata.Quota.Skeleton;
using Schemata.Quota.Skeleton.Control;
using Schemata.Quota.Skeleton.Entities;
using Schemata.Security.Foundation;
using Schemata.Security.Skeleton;
using Xunit;

namespace Schemata.Quota.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class QuotaControlShould
{
    private sealed class Factory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.UseEnvironment("Testing").UseContentRoot(AppContext.BaseDirectory);
    }

    [Fact]
    public async Task Authentication_And_Operation_Policies_Gate_Control_Calls() {
        using var factory = new Factory();
        using var anonymous = factory.CreateClient();
        using var challenge = await anonymous.PostAsync("/v1/quota:reserve", ReservePayload("anonymous"));
        Assert.Equal(HttpStatusCode.Unauthorized, challenge.StatusCode);

        using var deniedClient = Client(factory, "alice");
        using var denied = await deniedClient.PostAsync("/v1/quota:reserve", ReservePayload("denied"));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        using var reserveOnly = Client(factory, "alice", QuotaPolicies.Reserve);
        using var reserved = await reserveOnly.PostAsync("/v1/quota:reserve", ReservePayload("authorized"));
        Assert.Equal(HttpStatusCode.OK, reserved.StatusCode);
        var uid = await ReservationUidAsync(reserved);
        using var commitDenied = await reserveOnly.PostAsync("/v1/quota:commit", SettlePayload(uid));
        using var releaseDenied = await reserveOnly.PostAsync("/v1/quota:release", SettlePayload(uid));
        using var ledgerDenied = await reserveOnly.GetAsync("/v1/quota/ledger");
        Assert.Equal(HttpStatusCode.Forbidden, commitDenied.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, releaseDenied.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, ledgerDenied.StatusCode);
    }

    [Theory]
    [InlineData(QuotaHttpDispatchMode.Default, null, "quota.reserve", "custom.quota.reserve")]
    [InlineData(QuotaHttpDispatchMode.Default, "custom.quota.reserve", "custom.quota.reserve", "quota.reserve")]
    [InlineData(QuotaHttpDispatchMode.Default, "schemata-quota-reservation.quota.reserve", "schemata-quota-reservation.quota.reserve", "quota.reserve")]
    [InlineData(QuotaHttpDispatchMode.RabbitMqAfter, "schemata-quota-reservation.quota.reserve", "schemata-quota-reservation.quota.reserve", "quota.reserve")]
    public async Task Reserve_Matches_The_Resolved_Permission(QuotaHttpDispatchMode mode, string? configured, string permission, string otherPermission) {
        var matched = new List<string>();
        var factory = new QuotaDispatchFactory(mode, workerConfigure: services => {
            if (configured is not null) {
                services.AddScoped<IPermissionResolver>(sp => new ReservePermissionResolver(new DefaultPermissionResolver(sp), configured));
            }

            services.AddScoped<IPermissionMatcher>(sp =>
                new RecordingPermissionMatcher(new DefaultPermissionMatcher(sp.GetRequiredService<IOptions<SchemataSecurityOptions>>()), matched));
        });
        await factory.RunAsync(async unusedToken => {
            using var deniedClient = Client(factory, "alice", otherPermission);
            using var denied = await deniedClient.PostAsync("/v1/quota:reserve", ReservePayload("denied"));
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            if (factory.IsRemote) Assert.Single(factory.Broker!.Requests);

            using var allowedClient = Client(factory, "alice", permission);
            using var accepted = await allowedClient.PostAsync("/v1/quota:reserve", ReservePayload("accepted", amount: 2));
            var uid = await ReservationUidAsync(accepted);
            Assert.Equal(new[] { permission, permission }, matched);
            if (factory.IsRemote) Assert.Equal(2, factory.Broker!.Requests.Count);

            using var scope = factory.ExecutionServices.CreateScope();
            var contexts = scope.ServiceProvider.GetRequiredService<IDbContextFactory<QuotaTransportDbContext>>();
            await using var database = await contexts.CreateDbContextAsync();
            var reservation = Assert.Single(await database.Reservations.ToListAsync());
            Assert.Equal(uid, reservation.Uid);
            Assert.Equal("accepted", reservation.OperationId);
            Assert.Equal(QuotaReservationState.Pending, reservation.State);
        });
    }

    private sealed class ReservePermissionResolver(IPermissionResolver inner, string permission) : IPermissionResolver
    {
        public string Resolve(string operation, Type entity) =>
            operation == QuotaPolicies.Reserve && entity == typeof(SchemataQuotaReservation)
                ? permission
                : inner.Resolve(operation, entity);
    }

    private sealed class RecordingPermissionMatcher(IPermissionMatcher inner, List<string> matched) : IPermissionMatcher
    {
        public bool IsMatch(ClaimsPrincipal principal, string permission) {
            matched.Add(permission);
            return inner.IsMatch(principal, permission);
        }
    }

    [Fact]
    public async Task Unprotected_Host_Does_Not_Enforce_Authentication_Or_Authorization() {
        using var factory = new Factory().WithWebHostBuilder(builder => builder.UseEnvironment("Unprotected"));
        using var anonymous = factory.CreateClient();
        using var reserved = await anonymous.PostAsync("/v1/quota:reserve", ReservePayload("unprotected-op"));
        Assert.Equal(HttpStatusCode.OK, reserved.StatusCode);
        var uid = await ReservationUidAsync(reserved);

        using var committed = await anonymous.PostAsync("/v1/quota:commit", SettlePayload(uid));
        Assert.Equal(HttpStatusCode.OK, committed.StatusCode);

        using var ledger = await anonymous.GetAsync("/v1/quota/ledger");
        Assert.Equal(HttpStatusCode.OK, ledger.StatusCode);
    }

    [Fact]
    public async Task Named_Scheme_Authentication_Gates_Http_Control_Calls() {
        using var factory = new Factory().WithWebHostBuilder(builder => builder.UseEnvironment("NamedScheme"));
        using var anonymous = factory.CreateClient();
        using var challenge = await anonymous.PostAsync("/v1/quota:reserve", ReservePayload("named-anon"));
        Assert.Equal(HttpStatusCode.Unauthorized, challenge.StatusCode);

        using var authorized = Client(factory, "alice", QuotaPolicies.Reserve);
        using var reserved = await authorized.PostAsync("/v1/quota:reserve", ReservePayload("named-ok"));
        Assert.Equal(HttpStatusCode.OK, reserved.StatusCode);
    }

    [Fact]
    public async Task Denial_Error_Reports_Exact_Quota_Policy_Permission_Under_UseSecurity() {
        using var factory = new Factory();
        using var deniedClient = Client(factory, "alice");
        using var denied = await deniedClient.PostAsync("/v1/quota:reserve", ReservePayload("denied-msg"));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var body = await denied.Content.ReadAsStringAsync();
        Assert.Contains(QuotaPolicies.Reserve, body, StringComparison.Ordinal);
        Assert.DoesNotContain("schemata-quota-reservation", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Custom_Access_Provider_Allows_Without_Permission_Claim_And_Decorated_Resolver_Preserves_Policy() {
        using var accessFactory = new Factory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddScoped<Schemata.Security.Skeleton.IAccessProvider<Schemata.Quota.Skeleton.Entities.SchemataQuotaReservation, ReserveQuotaControlRequest>>(
                _ => new AllowReserveAccessProvider())));
        using var noClaimsClient = Client(accessFactory, "alice");
        using var allowed = await noClaimsClient.PostAsync("/v1/quota:reserve", ReservePayload("access-grant"));
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);

        using var decoratorFactory = new Factory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddScoped<Schemata.Security.Skeleton.IPermissionResolver>(
                sp => new TransparentPermissionResolver(new Schemata.Security.Foundation.DefaultPermissionResolver(sp)))));
        using var reserveOnly = Client(decoratorFactory, "alice", QuotaPolicies.Reserve);
        using var reserved = await reserveOnly.PostAsync("/v1/quota:reserve", ReservePayload("decorator-ok"));
        Assert.Equal(HttpStatusCode.OK, reserved.StatusCode);
        var uid = await ReservationUidAsync(reserved);
        using var commitDenied = await reserveOnly.PostAsync("/v1/quota:commit", SettlePayload(uid));
        Assert.Equal(HttpStatusCode.Forbidden, commitDenied.StatusCode);
        Assert.Contains(QuotaPolicies.Commit, await commitDenied.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    private sealed class AllowReserveAccessProvider
        : Schemata.Security.Skeleton.IAccessProvider<Schemata.Quota.Skeleton.Entities.SchemataQuotaReservation, ReserveQuotaControlRequest>
    {
        public Task<Schemata.Security.Skeleton.AccessDecision> HasAccessAsync(
            Schemata.Quota.Skeleton.Entities.SchemataQuotaReservation? entity,
            Schemata.Security.Skeleton.AccessContext<ReserveQuotaControlRequest> context,
            System.Security.Claims.ClaimsPrincipal? principal,
            System.Threading.CancellationToken ct = default
        ) => Task.FromResult(Schemata.Security.Skeleton.AccessDecision.Allowed);
    }

    private sealed class TransparentPermissionResolver(Schemata.Security.Skeleton.IPermissionResolver inner)
        : Schemata.Security.Skeleton.IPermissionResolver
    {
        public string Resolve(string operation, Type entity) => inner.Resolve(operation, entity);
    }

    [Fact]
    public async Task Reserve_Settle_And_Ledger_Expose_The_Same_Accounting_State() {

        using var factory = new Factory();
        using var client = Client(factory, "alice", AllPermissions());
        using var reserved = await client.PostAsync("/v1/quota:reserve", ReservePayload("commit-me", amount: 2));
        Assert.Equal(HttpStatusCode.OK, reserved.StatusCode);
        using var reservation = await JsonAsync(reserved);
        var uid = reservation.RootElement.GetProperty("reservation_uid").GetGuid();
        Assert.Equal("pending", reservation.RootElement.GetProperty("state").GetString());
        var account = Assert.Single(reservation.RootElement.GetProperty("accounts").EnumerateArray());
        Assert.Equal(2, Int64(account.GetProperty("reserved")));
        Assert.Equal(8, Int64(account.GetProperty("available")));

        using var committed = await client.PostAsync("/v1/quota:commit", SettlePayload(uid));
        Assert.Equal(HttpStatusCode.OK, committed.StatusCode);
        using var settled = await JsonAsync(committed);
        Assert.Equal("committed", settled.RootElement.GetProperty("state").GetString());
        Assert.Equal(2, Int64(Assert.Single(settled.RootElement.GetProperty("accounts").EnumerateArray()).GetProperty("committed")));

        using var second = await client.PostAsync("/v1/quota:reserve", ReservePayload("release-me"));
        var secondUid = await ReservationUidAsync(second);
        using var released = await client.PostAsync("/v1/quota:release", SettlePayload(secondUid));
        Assert.Equal(HttpStatusCode.OK, released.StatusCode);
        using var ledgerResponse = await client.GetAsync("/v1/quota/ledger?metric=calls&page_size=200");
        Assert.Equal(HttpStatusCode.OK, ledgerResponse.StatusCode);
        using var ledger = await JsonAsync(ledgerResponse);
        var entries = ledger.RootElement.GetProperty("entries").EnumerateArray().ToArray();
        Assert.Equal(2, entries.Length);
        Assert.Contains(entries, entry => entry.GetProperty("kind").GetString() == "commit" && Int64(entry.GetProperty("amount")) == 2);
        Assert.Contains(entries, entry => entry.GetProperty("kind").GetString() == "release" && entry.GetProperty("reservation_uid").GetGuid() == secondUid);
        var afterTime = Uri.EscapeDataString(entries[0].GetProperty("create_time").GetString()!);
        var afterUid = entries[0].GetProperty("uid").GetGuid();
        using var continued = await client.GetAsync($"/v1/quota/ledger?metric=calls&page_size=1&after_uid={afterUid}&after_create_time={afterTime}");
        Assert.Equal(HttpStatusCode.OK, continued.StatusCode);
        using var next = await JsonAsync(continued);
        Assert.Equal(entries[1].GetProperty("uid").GetGuid(),
            Assert.Single(next.RootElement.GetProperty("entries").EnumerateArray()).GetProperty("uid").GetGuid());

        using var bounded = await client.GetAsync("/v1/quota/ledger?page_size=201");
        Assert.Equal(HttpStatusCode.BadRequest, bounded.StatusCode);
    }

    [Theory]
    [InlineData("commit", "committed")]
    [InlineData("release", "released")]
    [Trait("Layer", "Integration")]
    public async Task Apply_Requested_Subject_To_Settlement(string method, string state) {
        using var factory = new Factory();
        using var client = Client(factory, "alice", AllPermissions());
        using var reserved = await client.PostAsync("/v1/quota:reserve", ReservePayload("private"));
        var uid = await ReservationUidAsync(reserved);
        using var denied = await client.PostAsync($"/v1/quota:{method}", SettlePayload(uid, "bob"));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var accepted = await client.PostAsync($"/v1/quota:{method}", SettlePayload(uid, "alice"));
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        using var body = await JsonAsync(accepted);
        Assert.Equal(state, body.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Delegation_And_Cross_Subject_Settlement_Are_Denied() {
        using var factory = new Factory();
        using var alice = Client(factory, "alice", AllPermissions());
        using var reserved = await alice.PostAsync("/v1/quota:reserve", ReservePayload("private"));
        var uid = await ReservationUidAsync(reserved);
        using var delegated = await alice.PostAsync("/v1/quota:reserve", ReservePayload("delegated", requestedSubject: "bob"));
        Assert.Equal(HttpStatusCode.Forbidden, delegated.StatusCode);

        using var bob = Client(factory, "bob", AllPermissions());
        using var stolen = await bob.PostAsync("/v1/quota:commit", SettlePayload(uid));
        Assert.Equal(HttpStatusCode.NotFound, stolen.StatusCode);
        using var delegatedLedger = await bob.GetAsync("/v1/quota/ledger?requested_subject=alice");
        Assert.Equal(HttpStatusCode.Forbidden, delegatedLedger.StatusCode);
        using var ledger = await bob.GetAsync("/v1/quota/ledger");
        Assert.Equal(HttpStatusCode.OK, ledger.StatusCode);
        using var body = await JsonAsync(ledger);
        Assert.Empty(body.RootElement.GetProperty("entries").EnumerateArray());
        Assert.Equal(1, (await AccountsAsync(factory)).Single().Reserved);
    }

    [Fact]
    public async Task Capacity_Errors_Preserve_Quota_And_Retry_Details() {
        using var factory = new Factory();
        using var client = Client(factory, "alice", AllPermissions());
        using var first = await client.PostAsync("/v1/quota:reserve", ReservePayload("full", limit: 1));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var rejected = await client.PostAsync("/v1/quota:reserve", ReservePayload("overflow", limit: 1));

        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(rejected.Headers.RetryAfter?.ToString()));
        using var body = await JsonAsync(rejected);
        var error = body.RootElement.GetProperty("error");
        Assert.Equal("RESOURCE_EXHAUSTED", error.GetProperty("status").GetString());
        var details = error.GetProperty("details").EnumerateArray().ToArray();
        var quota = Assert.Single(details, detail => detail.TryGetProperty("violations", out _));
        Assert.Equal("calls", Assert.Single(quota.GetProperty("violations").EnumerateArray()).GetProperty("quota_metric").GetString());
        Assert.Contains(details, detail => detail.TryGetProperty("retry_delay", out _));
        Assert.Equal(1, (await AccountsAsync(factory)).Single().Reserved);
    }

    [Theory]
    [InlineData("http-limit", 11, 1, "calls", QuotaConstants.Algorithms.FixedWindow, null)]
    [InlineData("http-version", 10, 2, "calls", QuotaConstants.Algorithms.FixedWindow, null)]
    [InlineData("http-metric", 10, 1, "unregistered", QuotaConstants.Algorithms.FixedWindow, null)]
    [InlineData("http-policy-algorithm", 10, 1, "calls", QuotaConstants.Algorithms.SlidingWindow, null)]
    [InlineData("http-subject", 10, 1, "calls", QuotaConstants.Algorithms.FixedWindow, "bob")]
    public async Task Admission_Rejects_Unapproved_Policies_Metrics_And_Subjects(
        string operation, long limit, int version, string metric, string algorithm, string? subject
    ) {
        using var factory = new Factory().WithWebHostBuilder(host => host.ConfigureServices(services =>
            services.AddQuotaPolicy(new("calls"),
                new("requests", 1, QuotaConstants.Algorithms.FixedWindow, 10, TimeSpan.FromMinutes(1), 10))));
        using var client = Client(factory, "alice", QuotaPolicies.Reserve);
        using var request = ReservePayload(operation, limit: limit, requestedSubject: subject, algorithm: algorithm,
            burst: 10, version: version, metric: metric);
        using var response = await client.PostAsync("/v1/quota:reserve", request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, await CountReservationsAsync(factory));
        Assert.Empty(await AccountsAsync(factory));
    }

    [Fact]
    public async Task New_Operation_Cannot_Change_An_Accounts_Policy_At_The_Same_Version() {
        using var factory = new Factory();
        using var client = Client(factory, "alice", QuotaPolicies.Reserve);
        using var seed = await client.PostAsync("/v1/quota:reserve", ReservePayload("initial", amount: 2));
        Assert.Equal(HttpStatusCode.OK, seed.StatusCode);

        using var response = await client.PostAsync("/v1/quota:reserve", ReservePayload("http-changed", limit: 11, burst: 10));

        Assert.Equal(HttpStatusCode.PreconditionFailed, response.StatusCode);
        Assert.Equal(1, await CountReservationsAsync(factory));
        Assert.Equal(2, Assert.Single(await AccountsAsync(factory)).Reserved);
    }

    [Theory]
    [InlineData(2L, 172800L, "2.00:00:00")]
    [InlineData(30_000L, 2_592_000_000L, "30000.00:00:00")]
    [InlineData(11_000_000L, null, null)]
    public async Task Capacity_Produces_Only_Representable_Json_And_Header_Retry(
        long burst, long? expectedSeconds, string? expectedJsonDelay
    ) {
        var period = TimeSpan.FromDays(1);
        using var factory = new Factory().WithWebHostBuilder(host => host.ConfigureServices(services => {
            services.AddSingleton<TimeProvider, FixedQuotaTime>();
            services.AddQuotaPolicy(new("calls"), new("requests", 1, QuotaConstants.Algorithms.TokenBucket, 1, period, burst));
        }));
        using var client = Client(factory, "alice", QuotaPolicies.Reserve);
        using var seed = await client.PostAsync("/v1/quota:reserve",
            ReservePayload("full", burst, 1, algorithm: QuotaConstants.Algorithms.TokenBucket, burst: burst, period: period));
        Assert.Equal(HttpStatusCode.OK, seed.StatusCode);

        using var rejected = await client.PostAsync("/v1/quota:reserve",
            ReservePayload("http-overflow", burst, 1, algorithm: QuotaConstants.Algorithms.TokenBucket, burst: burst, period: period));
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        using var body = await JsonAsync(rejected);
        var details = body.RootElement.GetProperty("error").GetProperty("details").EnumerateArray().ToArray();
        var quota = Assert.Single(details, item => item.TryGetProperty("violations", out _));
        var violation = Assert.Single(quota.GetProperty("violations").EnumerateArray());
        Assert.Equal("scope/alice", violation.GetProperty("subject").GetString());
        Assert.Equal("calls", violation.GetProperty("quota_metric").GetString());
        Assert.Equal("requests:1", violation.GetProperty("quota_id").GetString());

        var retries = details.Where(item => item.TryGetProperty("retry_delay", out _));
        if (expectedSeconds is { } seconds) {
            Assert.Equal(expectedJsonDelay, Assert.Single(retries).GetProperty("retry_delay").GetString());
            Assert.Equal(seconds.ToString(CultureInfo.InvariantCulture), Assert.Single(rejected.Headers.GetValues("Retry-After")));
        } else {
            Assert.Empty(retries);
            Assert.False(rejected.Headers.Contains("Retry-After"));
        }
        Assert.Equal(1, await CountReservationsAsync(factory));
    }

    private sealed class FixedQuotaTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 1, 5, 12, 0, 0, TimeSpan.Zero);
    }

    [Theory]
    [InlineData("unregistered", 10, 10)]
    [InlineData(QuotaConstants.Algorithms.FixedWindow, -1, 10)]
    [InlineData(QuotaConstants.Algorithms.FixedWindow, 10, -1)]
    public async Task Trusted_Caller_Mode_Rejects_Invalid_Policies_Without_Writing_Quota_State(string algorithm, long limit, long burst) {
        using var factory = new Factory();
        using var client = Client(factory, "alice", QuotaPolicies.Reserve);
        using var payload = ReservePayload("http-invalid", limit: limit, algorithm: algorithm, burst: burst);
        using var deadline = new CancellationTokenSource(BrokerPair.Timeout);

        using var response = await client.PostAsync("/v1/quota:reserve", payload, deadline.Token);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = await JsonAsync(response);
        Assert.Equal("INVALID_ARGUMENT", body.RootElement.GetProperty("error").GetProperty("status").GetString());
        Assert.Equal(0, await CountReservationsAsync(factory));
        Assert.Empty(await AccountsAsync(factory));
    }

    [Fact]
    public async Task Oversized_Token_Charge_Returns_Capacity_Error_With_Bounded_Retry() {
        using var factory = new Factory();
        using var client = Client(factory, "alice", AllPermissions());
        using var response = await client.PostAsync("/v1/quota:reserve", Json(new {
            operation_id = "huge", charges = new[] { new {
                policy = new { name = "tokens", version = 1, algorithm = QuotaConstants.Algorithms.TokenBucket,
                    limit = 1, period = "365.00:00:00", burst = 1 }, metric = "tokens", amount = 1_000_000_000L,
            } },
        }));
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        using var body = await JsonAsync(response);
        Assert.Equal("RESOURCE_EXHAUSTED", body.RootElement.GetProperty("error").GetProperty("status").GetString());
        Assert.Null(response.Headers.RetryAfter);
        Assert.False(response.Headers.Contains("Retry-After"));
        var details = body.RootElement.GetProperty("error").GetProperty("details").EnumerateArray().ToArray();
        Assert.DoesNotContain(details, detail => detail.TryGetProperty("retry_delay", out _));
        Assert.Single(details, detail => detail.TryGetProperty("violations", out _));
        Assert.Empty(await AccountsAsync(factory));
    }

    [Fact]
    public async Task Missing_Scope_Resolver_Fails_Closed() {
        using var factory = new Factory().WithWebHostBuilder(builder => builder.UseEnvironment("MissingScope"));
        using var client = Client(factory, "alice", AllPermissions());
        using var response = await client.PostAsync("/v1/quota:reserve", ReservePayload("unresolved"));

        Assert.Equal(HttpStatusCode.PreconditionFailed, response.StatusCode);
        using var body = await JsonAsync(response);
        Assert.Equal("FAILED_PRECONDITION", body.RootElement.GetProperty("error").GetProperty("status").GetString());
        Assert.Equal(0, await CountReservationsAsync(factory));
    }

    [Fact]
    public async Task Remote_Accounting_Commits_Independently_Of_A_Caller_Transaction() {
        using var factory = new Factory();
        using var client = Client(factory, "alice", AllPermissions());
        using (var response = await client.PostAsync("/v1/quota:reserve", ReservePayload("remote"))) {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Equal(1, await CountReservationsAsync(factory));
        using var caller = factory.Services.CreateScope();
        var transaction = caller.ServiceProvider.GetRequiredService<IQuotaStore>().Begin(IsolationLevel.Unspecified);
        await using (transaction) {
            await transaction.RollbackAsync();
        }

        Assert.Equal(1, await CountReservationsAsync(factory));
        Assert.Equal(1, (await AccountsAsync(factory)).Single().Reserved);
    }

    [Theory]
    [InlineData(QuotaHttpDispatchMode.Default)]
    [InlineData(QuotaHttpDispatchMode.RabbitMqAfter)]
    public async Task Reserve_Replay_Denial_And_429_Retry_After_Match_Across_Hosts(QuotaHttpDispatchMode dispatchMode) {
        var factory = new QuotaDispatchFactory(dispatchMode);
        await factory.RunAsync(async unusedToken => {

            // Unauthorized / forbidden denials never debit quota.
            using (var anon = factory.CreateClient())
            using (var chal = await anon.PostAsync("/v1/quota:reserve", ReservePayload("anon-op", amount: 1, limit: 3))) {
                Assert.Equal(HttpStatusCode.Unauthorized, chal.StatusCode);
            }

            using (var noPerm = Client(factory, "alice"))
            using (var denied = await noPerm.PostAsync("/v1/quota:reserve", ReservePayload("denied-op", amount: 1, limit: 3))) {
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            }

            Assert.Equal(0, await CountReservationsAsync(factory.ExecutionServices));

            using var alice = Client(factory, "alice", AllPermissions());

            // Same subject + fingerprint reserves only once (idempotent replay).
            using var first  = await alice.PostAsync("/v1/quota:reserve", ReservePayload("idem-op", amount: 2, limit: 3));
            using var replay = await alice.PostAsync("/v1/quota:reserve", ReservePayload("idem-op", amount: 2, limit: 3));
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            var uid1 = await ReservationUidAsync(first);
            var uid2 = await ReservationUidAsync(replay);
            Assert.Equal(uid1, uid2);
            Assert.Equal(1, await CountReservationsAsync(factory.ExecutionServices));
            Assert.Equal(2, Assert.Single(await AccountsAsync(factory.ExecutionServices)).Reserved);

            // Changed fingerprint for same operation_id rejected without extra debit.
            using var mismatch = await alice.PostAsync("/v1/quota:reserve", ReservePayload("idem-op", amount: 3, limit: 3));
            Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
            Assert.Equal(2, Assert.Single(await AccountsAsync(factory.ExecutionServices)).Reserved);

            // Capacity denial returns HTTP 429 preserving Quota violations + representable Retry-After and does NOT debit quota.
            using var overflow = await alice.PostAsync("/v1/quota:reserve", ReservePayload("overflow-op", amount: 2, limit: 3));
            Assert.Equal(HttpStatusCode.TooManyRequests, overflow.StatusCode);
            Assert.False(string.IsNullOrWhiteSpace(overflow.Headers.RetryAfter?.ToString()));
            using var overflowBody = await JsonAsync(overflow);
            var err = overflowBody.RootElement.GetProperty("error");
            Assert.Equal("RESOURCE_EXHAUSTED", err.GetProperty("status").GetString());
            var details = err.GetProperty("details").EnumerateArray().ToArray();
            var quotaDetail = Assert.Single(details, d => d.TryGetProperty("violations", out _));
            Assert.Equal("calls", Assert.Single(quotaDetail.GetProperty("violations").EnumerateArray()).GetProperty("quota_metric").GetString());
            Assert.Contains(details, d => d.TryGetProperty("retry_delay", out _));
            Assert.Equal(2, Assert.Single(await AccountsAsync(factory.ExecutionServices)).Reserved);

            // Commit and verify ledger across hosts.
            using var committed = await alice.PostAsync("/v1/quota:commit", SettlePayload(uid1));
            Assert.Equal(HttpStatusCode.OK, committed.StatusCode);
            using var ledgerResp = await alice.GetAsync("/v1/quota/ledger?metric=calls");
            Assert.Equal(HttpStatusCode.OK, ledgerResp.StatusCode);
            using var ledgerDoc = await JsonAsync(ledgerResp);
            Assert.Single(ledgerDoc.RootElement.GetProperty("entries").EnumerateArray());

            if (factory.IsRemote) {
                Assert.NotEmpty(factory.Broker!.Requests);
            }
        });
    }

    private static HttpClient Client(WebApplicationFactory<Program> factory, string subject, params string[] permissions) {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Subject", subject);
        if (permissions.Length > 0) client.DefaultRequestHeaders.Add("X-Permissions", string.Join(",", permissions));
        return client;
    }

    private static string[] AllPermissions() => [QuotaPolicies.Reserve, QuotaPolicies.Commit, QuotaPolicies.Release, QuotaPolicies.Ledger];

    private static StringContent ReservePayload(
        string operationId,
        long amount = 1,
        long limit = 10,
        string? requestedSubject = null,
        string algorithm = QuotaConstants.Algorithms.FixedWindow,
        long? burst = null,
        int version = 1,
        string metric = "calls",
        TimeSpan? period = null
    ) {
        var payload = new Dictionary<string, object?> {
            ["operation_id"] = operationId,
            ["requested_subject"] = requestedSubject,
            ["charges"] = new[] {
                new {
                    policy = new {
                        name = "requests", version, algorithm,
                        limit, period = period ?? TimeSpan.FromMinutes(1), burst = burst ?? limit,
                    },
                    metric, amount,
                },
            },
            ["expires_at"] = null,
        };
        return Json(payload);
    }

    private static StringContent SettlePayload(Guid uid, string? subject = null) =>
        Json(new Dictionary<string, object?> { ["reservation_uid"] = uid, ["requested_subject"] = subject });


    private static StringContent Json(object payload) =>
        new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    private static async Task<Guid> ReservationUidAsync(HttpResponseMessage response) {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = await JsonAsync(response);
        return body.RootElement.GetProperty("reservation_uid").GetGuid();
    }

    private static async Task<JsonDocument> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync());

    private static long Int64(JsonElement value) => value.ValueKind == JsonValueKind.String
        ? long.Parse(value.GetString()!, NumberStyles.Integer, CultureInfo.InvariantCulture)
        : value.GetInt64();

    private static Task<int> CountReservationsAsync(WebApplicationFactory<Program> factory) =>
        CountReservationsAsync(factory.Services);

    private static async Task<int> CountReservationsAsync(IServiceProvider services) {
        using var scope = services.CreateScope();
        var contexts = scope.ServiceProvider.GetRequiredService<IDbContextFactory<QuotaTransportDbContext>>();
        await using var database = await contexts.CreateDbContextAsync();
        return await database.Reservations.CountAsync();
    }

    private static Task<List<Schemata.Quota.Skeleton.Entities.SchemataQuotaAccount>> AccountsAsync(
        WebApplicationFactory<Program> factory
    ) => AccountsAsync(factory.Services);

    private static async Task<List<Schemata.Quota.Skeleton.Entities.SchemataQuotaAccount>> AccountsAsync(
        IServiceProvider services
    ) {
        using var scope = services.CreateScope();
        var contexts = scope.ServiceProvider.GetRequiredService<IDbContextFactory<QuotaTransportDbContext>>();
        await using var database = await contexts.CreateDbContextAsync();
        return await database.Accounts.ToListAsync();
    }
}
