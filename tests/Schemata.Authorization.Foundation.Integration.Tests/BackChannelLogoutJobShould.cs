using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Features;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Tests;
using Schemata.Core;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

/// <summary>
///     Behavioral coverage for <see cref="BackChannelLogoutJob<SchemataSecurity>" />: the logout token is signed at
///     execution time from the recipient facts carried as job variables, and every delivery
///     failure propagates so Scheduling records the execution failed.
/// </summary>
[Trait("Layer", "Integration")]
public class BackChannelLogoutJobShould
{
    private const string Issuer = "https://as.example";
    private static readonly AdviceContext EmptyAdvice = new(new ServiceCollection().BuildServiceProvider());

    [Fact]
    public async Task Sign_At_Execution_Time_And_Post_The_Logout_Token_Form() {
        var clock   = new FakeTimeProvider(new(2026, 9, 24, 12, 0, 0, TimeSpan.Zero));
        var handler = new StubHandler(_ => new(HttpStatusCode.OK));
        var job     = CreateJob(handler, clock);
        var context = Context(new());

        clock.Advance(TimeSpan.FromMinutes(1));
        await job.ExecuteAsync(context, EmptyAdvice, CancellationToken.None);

        Assert.NotNull(handler.Request);
        Assert.Equal(HttpMethod.Post, handler.Request.Method);
        Assert.Equal("https://rp.example/logout", handler.Request.RequestUri?.ToString());
        var jwt = new JsonWebTokenHandler().ReadJsonWebToken(FormValue(handler.Body, Parameters.LogoutToken));
        Assert.Equal(TokenMediaTypes.Logout, jwt.Typ);
        Assert.Equal(Issuer, jwt.Issuer);
        Assert.Equal("client-1", jwt.Audiences.Single());
        Assert.Equal("user-1", jwt.GetClaim(IdentityClaims.Subject).Value);
        Assert.Equal("sid-1", jwt.GetClaim(Claims.SessionId).Value);
        Assert.Contains("backchannel-logout", jwt.GetClaim(Claims.Events).Value);
        Assert.False(string.IsNullOrWhiteSpace(jwt.GetClaim(Claims.JwtId).Value));
        Assert.Equal(clock.GetUtcNow().UtcDateTime + TimeSpan.FromMinutes(2), jwt.ValidTo);
        Assert.Equal("https://rp.example/logout", context.Execution?.Output);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, jwt.IssuedAt);
    }

    [Fact]
    public async Task Use_The_Rs256_Id_Token_Default_Even_With_A_Different_Primary_Key() {
        var clock = new FakeTimeProvider(new(2026, 9, 24, 12, 0, 0, TimeSpan.Zero));
        var handler = new StubHandler(_ => new(HttpStatusCode.OK));
        var job = CreateJob(handler, clock, SecurityConstants.Algorithms.P256, SecurityConstants.Algorithms.Rsa);

        await job.ExecuteAsync(Context(), EmptyAdvice, CancellationToken.None);

        var jwt = new JsonWebTokenHandler().ReadJsonWebToken(FormValue(handler.Body, Parameters.LogoutToken));
        Assert.Equal(SigningAlgorithms.RsaSha256, jwt.Alg);
    }

    [Fact]
    public async Task Sign_The_Logout_Token_With_The_Registered_Algorithm_When_The_Issuer_Serves_It() {
        var clock   = new FakeTimeProvider(new(2026, 9, 24, 12, 0, 0, TimeSpan.Zero));
        var handler = new StubHandler(_ => new(HttpStatusCode.OK));
        // The rsa row is the primary key (RS256); the requested algorithm must select the p-256
        // row instead, so a dropped or ignored variable would surface as RS256.
        var job     = CreateJob(handler, clock, SecurityConstants.Algorithms.Rsa, SecurityConstants.Algorithms.P256);
        var context = Context();
        context.Variables = context.Variables.ToDictionary(
            pair => pair.Key,
            pair => pair.Key == BackChannelLogoutService.VariableKeys.SigningAlgorithm
                ? SigningAlgorithms.EcdsaSha256
                : pair.Value);

        await job.ExecuteAsync(context, EmptyAdvice, CancellationToken.None);

        Assert.NotNull(handler.Request);
        var jwt = new JsonWebTokenHandler().ReadJsonWebToken(FormValue(handler.Body, Parameters.LogoutToken));
        Assert.Equal(SigningAlgorithms.EcdsaSha256, jwt.Alg);
    }

    [Fact]
    public async Task Throw_Before_Any_Http_When_The_Registered_Algorithm_Is_Not_Served() {
        var handler = new StubHandler(_ => new(HttpStatusCode.OK));
        var job     = CreateJob(handler, new(),
            SecurityConstants.Algorithms.Rsa, SecurityConstants.Algorithms.P256);
        var context = Context();
        context.Variables = context.Variables.ToDictionary(
            pair => pair.Key,
            pair => pair.Key == BackChannelLogoutService.VariableKeys.SigningAlgorithm
                ? SigningAlgorithms.EcdsaSha512
                : pair.Value);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => job.ExecuteAsync(context, EmptyAdvice, CancellationToken.None));

        Assert.Contains(SigningAlgorithms.EcdsaSha512, failure.Message);
        Assert.Null(handler.Request);
    }

    [Fact]
    public async Task Throw_When_The_Uri_Variable_Is_Missing() {
        var handler = new StubHandler(_ => new(HttpStatusCode.OK));
        var job     = CreateJob(handler, new());
        var context = Context();
        context.Variables = context.Variables
                                   .Where(pair => pair.Key != BackChannelLogoutService.VariableKeys.Uri)
                                   .ToDictionary(pair => pair.Key, pair => pair.Value);

        await Assert.ThrowsAsync<InvalidOperationException>(() => job.ExecuteAsync(context, EmptyAdvice, CancellationToken.None));
        Assert.Null(handler.Request);
    }

    [Fact]
    public async Task Throw_When_The_Audience_Variable_Is_Missing() {
        var handler = new StubHandler(_ => new(HttpStatusCode.OK));
        var job     = CreateJob(handler, new());
        var context = Context();
        context.Variables = context.Variables
                                   .Where(pair => pair.Key != BackChannelLogoutService.VariableKeys.Audience)
                                   .ToDictionary(pair => pair.Key, pair => pair.Value);

        await Assert.ThrowsAsync<InvalidOperationException>(() => job.ExecuteAsync(context, EmptyAdvice, CancellationToken.None));
        Assert.Null(handler.Request);
    }

    [Fact]
    public async Task Throw_On_A_Non_Success_Response() {
        var handler = new StubHandler(_ => new(HttpStatusCode.BadGateway));
        var job     = CreateJob(handler, new());

        await Assert.ThrowsAsync<HttpRequestException>(() => job.ExecuteAsync(Context(), EmptyAdvice, CancellationToken.None));
    }

    [Fact]
    public async Task Propagate_A_Transport_Failure() {
        var handler = new StubHandler(_ => throw new HttpRequestException("connection refused"));
        var job     = CreateJob(handler, new());

        var failure = await Assert.ThrowsAsync<HttpRequestException>(
            () => job.ExecuteAsync(Context(), EmptyAdvice, CancellationToken.None));
        Assert.Equal("connection refused", failure.Message);
    }

    [Fact]
    public async Task Propagate_Cancellation() {
        var handler = new StubHandler(_ => new(HttpStatusCode.OK));
        var job     = CreateJob(handler, new());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => job.ExecuteAsync(Context(), EmptyAdvice, new(canceled: true)));
    }

    [Fact]
    public async Task Throw_When_Both_Subject_And_Sid_Are_Missing() {
        var handler = new StubHandler(_ => new(HttpStatusCode.OK));
        var job     = CreateJob(handler, new());
        var context = Context();
        context.Variables = context.Variables
                                   .Where(pair => pair.Key is not BackChannelLogoutService.VariableKeys.Subject
                                                            and not BackChannelLogoutService.VariableKeys.SessionId)
                                   .ToDictionary(pair => pair.Key, pair => pair.Value);

        await Assert.ThrowsAsync<InvalidOperationException>(() => job.ExecuteAsync(context, EmptyAdvice, CancellationToken.None));
        Assert.Null(handler.Request);
    }

    [Fact]
    public async Task Throw_When_Both_Subject_And_Sid_Are_Blank() {
        var handler = new StubHandler(_ => new(HttpStatusCode.OK));
        var job     = CreateJob(handler, new());
        var context = Context();
        context.Variables = context.Variables.ToDictionary(
            pair => pair.Key,
            pair => pair.Key is BackChannelLogoutService.VariableKeys.Subject
                              or BackChannelLogoutService.VariableKeys.SessionId
                ? "   "
                : pair.Value);

        await Assert.ThrowsAsync<InvalidOperationException>(() => job.ExecuteAsync(context, EmptyAdvice, CancellationToken.None));
        Assert.Null(handler.Request);
    }

    [Fact]
    public async Task Succeed_When_Subject_Is_Supplied_And_Sid_Is_Missing() {
        var handler = new StubHandler(_ => new(HttpStatusCode.OK));
        var job     = CreateJob(handler, new());
        var context = Context();
        context.Variables = context.Variables
                                   .Where(pair => pair.Key != BackChannelLogoutService.VariableKeys.SessionId)
                                   .ToDictionary(pair => pair.Key, pair => pair.Value);

        await job.ExecuteAsync(context, EmptyAdvice, CancellationToken.None);

        Assert.NotNull(handler.Request);
        var jwt = new JsonWebTokenHandler().ReadJsonWebToken(FormValue(handler.Body, Parameters.LogoutToken));
        Assert.Equal("user-1", jwt.GetClaim(IdentityClaims.Subject).Value);
        Assert.False(jwt.TryGetPayloadValue<string>(Claims.SessionId, out _));
    }

    [Fact]
    public async Task Succeed_When_Sid_Is_Supplied_And_Subject_Is_Missing() {
        var handler = new StubHandler(_ => new(HttpStatusCode.OK));
        var job     = CreateJob(handler, new());
        var context = Context();
        context.Variables = context.Variables
                                   .Where(pair => pair.Key != BackChannelLogoutService.VariableKeys.Subject)
                                   .ToDictionary(pair => pair.Key, pair => pair.Value);

        await job.ExecuteAsync(context, EmptyAdvice, CancellationToken.None);

        Assert.NotNull(handler.Request);
        var jwt = new JsonWebTokenHandler().ReadJsonWebToken(FormValue(handler.Body, Parameters.LogoutToken));
        Assert.Equal("sid-1", jwt.GetClaim(Claims.SessionId).Value);
        Assert.False(jwt.TryGetPayloadValue<string>(IdentityClaims.Subject, out _));
    }

    [Fact]
    public async Task Reject_Http_Uri_Unless_AllowHttpUris_Or_AllowHttpLogoutUris_Is_Enabled() {
        var handler = new StubHandler(_ => new(HttpStatusCode.OK));
        var context = Context();
        context.Variables = new Dictionary<string, string?>(context.Variables) {
            [BackChannelLogoutService.VariableKeys.Uri] = "http://rp.example/logout",
        };

        var deniedJob = CreateJob(handler, new());
        await Assert.ThrowsAsync<InvalidOperationException>(() => deniedJob.ExecuteAsync(context, EmptyAdvice, CancellationToken.None));
        Assert.Null(handler.Request);

        var allowedOptions = new SchemataAuthorizationOptions { Issuer = Issuer, AllowHttpUris = true };
        var allowedJob = new BackChannelLogoutJob<SchemataSecurity>(
            new StubFactory(handler),
            TestSecurityKeys.CreateTokenService(allowedOptions),
            Options.Create(allowedOptions));
        await allowedJob.ExecuteAsync(context, EmptyAdvice, CancellationToken.None);
        Assert.NotNull(handler.Request);
    }

    [Fact]
    public async Task Send_The_Logout_Job_Through_The_Host_Configured_Client() {
        var services = new ServiceCollection();
        new BackChannelLogoutFeature<SchemataApplication, SchemataSubjectMapping, SchemataSecurity, SchemataToken>()
            .ConfigureServices(services, new(), new());

        var handler = new StubHandler(_ => new(HttpStatusCode.OK));
        HttpClient? client = null;
        services.AddHttpClient(nameof(BackChannelLogoutService))
                .ConfigureHttpClient(value => {
                    value.Timeout = TimeSpan.FromSeconds(42);
                    client = value;
                })
                .ConfigurePrimaryHttpMessageHandler(() => handler);

        var options = new SchemataAuthorizationOptions { Issuer = Issuer };
        services.AddSingleton(Options.Create(options));
        services.AddSingleton(TestSecurityKeys.CreateTokenService(options));

        await using var provider = services.BuildServiceProvider();
        var registered = Assert.Single(provider.GetRequiredService<IOptions<SchemataSchedulingOptions>>().Value.Jobs,
            entry => entry.JobType == typeof(BackChannelLogoutJob<SchemataSecurity>));
        Assert.Null(registered.Schedule);
        var registry = new DefaultScheduledJobRegistry();
        registry.RegisterAll([registered.JobType]);
        Assert.Equal("schemata.authorization.logout.backchannel", registry.ResolveKey(registered.JobType));
        var jobType = registry.Resolve("schemata.authorization.logout.backchannel");
        Assert.NotNull(jobType);
        var job = Assert.IsAssignableFrom<IScheduledJob>(provider.GetRequiredService(jobType));

        await job.ExecuteAsync(Context(), EmptyAdvice, CancellationToken.None);

        Assert.Equal(HttpMethod.Post, handler.Request?.Method);
        Assert.Equal("https://rp.example/logout", handler.Request?.RequestUri?.ToString());
        Assert.Equal("client-1", new JsonWebTokenHandler().ReadJsonWebToken(FormValue(handler.Body, Parameters.LogoutToken)).Audiences.Single());
        Assert.Equal(TimeSpan.FromSeconds(42), client?.Timeout);
    }

    private static BackChannelLogoutJob<SchemataSecurity> CreateJob(HttpMessageHandler handler, FakeTimeProvider clock) {
        var options = new SchemataAuthorizationOptions { Issuer = Issuer };
        return new(
            new StubFactory(handler),
            TestSecurityKeys.CreateTokenService(options, time: clock),
            Options.Create(options),
            clock);
    }

    private static BackChannelLogoutJob<SchemataSecurity> CreateJob(HttpMessageHandler handler, FakeTimeProvider clock, params string[] algorithms) {
        var options = new SchemataAuthorizationOptions { Issuer = Issuer };
        var store   = new TestSecurityStore();
        var created = new DateTime(2026, 9, 24, 0, 0, 0, DateTimeKind.Utc);
        var offset  = 0;
        foreach (var algorithm in algorithms) {
            TestSecurityKeys.AddSigningRow(store, options.Issuer, algorithm)
                            .CreateTime = created.AddMinutes(algorithms.Length - offset++);
        }

        return new(
            new StubFactory(handler),
            TestSecurityKeys.CreateTokenService(options, store, time: clock, seed: false),
            Options.Create(options),
            clock);
    }

    private static JobContext Context(SchemataJobExecution? execution = null) {
        return new() {
            Execution = execution,
            Variables = new Dictionary<string, string?> {
                [BackChannelLogoutService.VariableKeys.Uri]              = "https://rp.example/logout",
                [BackChannelLogoutService.VariableKeys.Audience]         = "client-1",
                [BackChannelLogoutService.VariableKeys.Subject]          = "user-1",
                [BackChannelLogoutService.VariableKeys.SessionId]        = "sid-1",
                [BackChannelLogoutService.VariableKeys.SigningAlgorithm] = null,
            },
        };
    }

    private static string FormValue(string? body, string key) {
        Assert.NotNull(body);
        var pair = Assert.Single(body.Split('&'));
        var parts = pair.Split('=', 2);
        Assert.Equal(key, parts[0]);
        return parts[1];
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string?             Body    { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct) {
            Request = request;
            Body    = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return respond(request);
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) {
            return new(handler);
        }
    }
}
