using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using System.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Foundation.Integration.Tests.Fixtures;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class LogoutHttpShould
{
    [Theory]
    [InlineData(ResponseTypes.IdToken)]
    [InlineData("none")]
    public async Task Oidc_Callback_Without_Credential_Rows_Publishes_A_Durable_Logout_Participant(string responseType) {
        using var factory = new WebAppFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var apps = services.GetRequiredService<IApplicationManager<SchemataApplication>>();
        var app = (await apps.FindByClientIdAsync("test-client"))!;
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new("sub", "users/callback-only"), new(Claims.ClientId, app.ClientId!),
            new(Claims.SessionId, "callback-session"),
        ], "test"));
        var signIn = services.GetRequiredService<IAuthorizationSignInService>();

        var response = await signIn.IssueAsync(principal, new Dictionary<string, string?> {
            [Properties.ResponseType] = responseType,
            [Properties.RedirectUri] = "https://client.example/callback",
            [Properties.ResponseMode] = ResponseModes.FormPost,
            [Properties.GrantType] = GrantTypes.AuthorizationCode,
            [Properties.Scope] = Scopes.OpenId,
            [Properties.SessionId] = "callback-session",
            [Properties.GrantProfile] = GrantProfiles.OpenIdConnect,
        }, AuthorizationSignInResponseKind.Callback);

        Assert.NotNull(response.Callback);
        Assert.Equal(responseType == ResponseTypes.IdToken, response.Callback.Parameters.ContainsKey(Parameters.IdToken));
        using var verify = factory.Services.CreateScope();
        var tokens = verify.ServiceProvider.GetRequiredService<ITokenStore<SchemataToken>>();
        Assert.Equal(app.CanonicalName, Assert.Single(await tokens.ListParticipantsAsync("users/callback-only", "callback-session")));
        await using var repository = verify.ServiceProvider.GetRequiredService<IRepository<SchemataToken>>();
        Assert.False(await repository.AnyAsync(q => System.Linq.Queryable.Where(q,
            t => t.Parent == "users/callback-only" && t.SessionId == "callback-session"
              && (t.Type == TokenTypes.AccessToken || t.Type == TokenTypes.AuthorizationCode || t.Type == TokenTypes.RefreshToken))));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Redirect_Waits_For_Back_Channel_Delivery(bool confirm, bool rpFails) {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero));
        var scheduler = new CapturingScheduler(ExecutionState.Pending);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource<Operation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations = new Mock<IOperationService>(MockBehavior.Strict);
        operations.Setup(s => s.WaitAsync("operations/notify", It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                  .Returns((string _, AdviceContext _, CancellationToken ct) => {
                      waiting.SetResult();
                      return new ValueTask<Operation>(settled.Task.WaitAsync(ct));
                  });

        using var rp = new RelyingParty(rpFails ? HttpStatusCode.BadGateway : HttpStatusCode.NoContent);
        using var factory = Factory(clock).WithServices(services => {
            services.AddSingleton<IScheduler>(scheduler);
            services.AddSingleton(operations.Object);
            services.AddHttpClient(nameof(BackChannelLogoutService))
                .ConfigurePrimaryHttpMessageHandler(() => rp);
        });
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        var hint = await IssueAsync(factory, clock, backChannel: true);
        var subject = new JsonWebToken(hint).Subject;
        Assert.NotEqual("users/alice", subject);
        var discovery = await client.GetFromJsonAsync<JsonElement>("/.well-known/openid-configuration");
        Assert.True(discovery.GetProperty("backchannel_logout_supported").GetBoolean());

        Uri? interaction = null;
        if (confirm) {
            using var pending = await client.GetAsync(Request(hint));
            Assert.Equal("/interact", pending.Headers.Location!.AbsolutePath);
            interaction = pending.Headers.Location;
        }
        await LoginAsync(client, "sid-a");
        using var requestTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var responseTask = interaction is null
            ? client.GetAsync(Request(hint), requestTimeout.Token)
            : ApproveAsync(client, interaction, requestTimeout.Token);
        using var scope = factory.Services.CreateScope();
        try {
            if (await Task.WhenAny(waiting.Task, responseTask).WaitAsync(requestTimeout.Token) == responseTask) {
                using var early = await responseTask;
                Assert.Fail($"Logout returned {early.StatusCode} ({early.Headers.Location}) before notification observation: "
                    + await early.Content.ReadAsStringAsync());
            }
            Assert.False(responseTask.IsCompleted);
            Assert.Null(rp.Body);
            await AssertTargetsAsync(factory, retired: false, invalidated: true);

            var context = Assert.IsType<JobContext>(scheduler.Context);
            var job = scope.ServiceProvider.GetRequiredService<BackChannelLogoutJob<SchemataSecurity>>();
            var advice = new AdviceContext(scope.ServiceProvider);
            Operation outcome;
            if (rpFails) {
                await Assert.ThrowsAsync<HttpRequestException>(() => job.ExecuteAsync(context, advice, requestTimeout.Token));
                Assert.Null(context.Execution?.Output);
                outcome = new() { Done = true, Error = new() { Code = 2, Message = "RP failed" } };
            } else {
                await job.ExecuteAsync(context, advice, requestTimeout.Token);
                Assert.Equal("https://client.example/backchannel", context.Execution?.Output);
                outcome = new() { Done = true, Response = new() { Output = context.Execution?.Output } };
            }
            Assert.False(responseTask.IsCompleted);
            settled.SetResult(outcome);
        } finally {
            if (settled.TrySetCanceled()) requestTimeout.Cancel();
        }

        using var response = await responseTask;
        if (rpFails) {
            await AssertLogoutErrorAsync(response);
        } else {
            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
            Assert.Equal("https://client.example/done?state=state%20%26%20value", response.Headers.Location!.OriginalString);
        }
        AssertLogoutCookies(response);
        await AssertTargetsAsync(factory, retired: !rpFails, invalidated: true);

        var signed = HttpUtility.ParseQueryString(rp.Body!)[Parameters.LogoutToken]!;
        Assert.NotNull(await scope.ServiceProvider.GetRequiredService<TokenService<SchemataSecurity>>().Validate(signed, "logout-client"));
        var logoutToken = new JsonWebToken(signed);
        Assert.Equal(subject, logoutToken.Subject);
        Assert.Equal("logout-client", Assert.Single(logoutToken.Audiences));
        Assert.Equal("sid-a", logoutToken.GetClaim(Claims.SessionId).Value);
        Assert.Equal(SigningAlgorithms.RsaSha256, logoutToken.Alg);
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("rejected")]
    [InlineData("throw")]
    [InlineData("unknown")]
    [InlineData("confirmed")]
    public async Task Logout_Preserves_Cookie_Effects_And_Distinguishes_Submission_Outcomes(string outcome) {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero));
        var state = outcome switch {
            "confirmed" => ExecutionState.Succeeded,
            "unknown" => ExecutionState.Pending,
            _ => ExecutionState.Failed,
        };
        var scheduler = new CapturingScheduler(state, outcome == "throw" ? new IOException("Submission response lost.") : null);
        var schedulerInstalled = outcome != "absent";
        var operations = new Mock<IOperationService>(MockBehavior.Strict);
        operations.Setup(s => s.WaitAsync("operations/notify", It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(new Operation { Done = false });
        using var factory = Factory(clock).WithServices(services => {
            if (schedulerInstalled) services.AddSingleton<IScheduler>(scheduler);
            if (outcome == "unknown") services.AddSingleton(operations.Object);
        });
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        var hint = await IssueAsync(factory, clock, backChannel: true);
        await LoginAsync(client, "sid-a");
        var discovery = await client.GetFromJsonAsync<JsonElement>("/.well-known/openid-configuration");
        Assert.Equal(schedulerInstalled, discovery.TryGetProperty("backchannel_logout_supported", out var advertised) && advertised.GetBoolean());

        using var response = await client.GetAsync(Request(hint));
        AssertLogoutCookies(response);
        var success = outcome is "absent" or "confirmed";
        if (success) {
            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
            Assert.Equal("https://client.example/done?state=state%20%26%20value", response.Headers.Location!.OriginalString);
        } else {
            await AssertLogoutErrorAsync(response);
        }

        Assert.Equal(schedulerInstalled ? 1 : 0, scheduler.Submissions);
        await AssertTargetsAsync(factory, retired: success, invalidated: true);
        using var session = JsonDocument.Parse(await client.GetStringAsync("/test/session"));
        Assert.Equal(JsonValueKind.Null, session.RootElement.GetProperty("subject").ValueKind);
    }

    [Fact]
    public async Task Local_Logout_Still_Completes_After_Submission_Without_A_Relying_Party_Return() {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero));
        var scheduler = new CapturingScheduler(ExecutionState.Pending);
        using var factory = Factory(clock).WithServices(services => services.AddSingleton<IScheduler>(scheduler));
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        var hint = await IssueAsync(factory, clock, backChannel: true);
        await LoginAsync(client, "sid-a");

        using var response = await client.GetAsync("/Connect/EndSession?id_token_hint=" + Uri.EscapeDataString(hint));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Null(response.Headers.Location);
        AssertLogoutCookies(response);
        Assert.Equal(1, scheduler.Submissions);
        await AssertTargetsAsync(factory, retired: true, invalidated: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Logout_Times_Out_Without_Redirect_Or_Retiring_Participation(bool returnsLateSuccess) {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero));
        var scheduler = new CapturingScheduler(ExecutionState.Pending);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource<Operation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations = new Mock<IOperationService>(MockBehavior.Strict);
        operations.Setup(s => s.WaitAsync("operations/notify", It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                  .Returns((string _, AdviceContext _, CancellationToken ct) => {
                      waiting.SetResult();
                      return new ValueTask<Operation>(returnsLateSuccess ? settled.Task : settled.Task.WaitAsync(ct));
                  });

        using var factory = Factory(clock).WithServices(services => {
            services.AddSingleton<IScheduler>(scheduler);
            services.AddSingleton(operations.Object);
        });
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        var hint = await IssueAsync(factory, clock, backChannel: true);
        await LoginAsync(client, "sid-a");

        using var requestTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var responseTask = client.GetAsync(Request(hint), requestTimeout.Token);
        try {
            Assert.Same(waiting.Task, await Task.WhenAny(waiting.Task, responseTask).WaitAsync(requestTimeout.Token));
            clock.Advance(TimeSpan.FromMinutes(1));
        } finally {
            if (returnsLateSuccess) {
                settled.SetResult(new Operation { Done = true, Response = new() { Output = "https://client.example/backchannel" } });
            }
        }

        using var response = await responseTask;
        await AssertLogoutErrorAsync(response);
        AssertLogoutCookies(response);
        Assert.Equal(1, scheduler.Submissions);
        await AssertTargetsAsync(factory, retired: false, invalidated: true);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Collected_And_Explicit_Cookies_Keep_Their_Order_For_Each_Response(bool fail, bool embed) {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero));
        var endpoint = new CookieOutcomeEndpoint(embed);
        using var factory = Factory(clock).WithServices(services => services.AddSingleton<EndSessionEndpoint>(endpoint));
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false, HandleCookies = false });
        using var response = await client.GetAsync($"/Connect/EndSession?state={(fail ? "fail" : "apply")}");

        if (fail) {
            await AssertLogoutErrorAsync(response);
        } else {
            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
            Assert.Equal("https://client.example/done", response.Headers.Location!.OriginalString);
        }

        var cookies = response.Headers.GetValues("Set-Cookie").Select(header => header.Split(';')[0]).ToArray();
        Assert.Equal([
            "schemata.opstate.sid=",
            $"schemata.opstate={endpoint.CollectedState}",
            "schemata.opstate.sid=",
            $"schemata.opstate={endpoint.CollectedState}",
            "schemata.opstate.sid=replacement%7CdXNlcnMvYWxpY2U%3D",
            $"schemata.opstate={endpoint.CollectedState}",
            "schemata.opstate=explicit",
            "schemata.opstate.sid=",
        ], cookies);
        using var next = await client.GetAsync("/Connect/EndSession");
        Assert.Equal(HttpStatusCode.NoContent, next.StatusCode);
        Assert.False(next.Headers.Contains("Set-Cookie"));

        using var firstUse = await client.GetAsync("/Connect/EndSession?state=reuse");
        Assert.Equal([$"schemata.opstate={endpoint.CollectedState}", "schemata.opstate=explicit"],
            firstUse.Headers.GetValues("Set-Cookie").Select(header => header.Split(';')[0]).ToArray());
        using var repeated = await client.GetAsync("/Connect/EndSession?state=explicit");
        Assert.Equal(["schemata.opstate=explicit"],
            repeated.Headers.GetValues("Set-Cookie").Select(header => header.Split(';')[0]).ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Current_Native_Host_Logout_Clears_Only_The_Target_And_Returns_State(bool expired) {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero));
        using var factory = Factory(clock);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        var hint = await IssueAsync(factory, clock);
        if (expired) clock.Advance(TimeSpan.FromHours(2));
        await LoginAsync(client, "sid-a");
        using var response = await client.GetAsync(Request(hint));
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("https://client.example/done?state=state%20%26%20value", response.Headers.Location!.OriginalString);
        using var session = JsonDocument.Parse(await client.GetStringAsync("/test/session"));
        Assert.Equal(JsonValueKind.Null, session.RootElement.GetProperty("subject").ValueKind);
        await AssertTargetsAsync(factory, retired: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cookieless_Hint_Preserves_Validated_Authority_For_Confirmation(bool expired) {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero));
        using var factory = Factory(clock);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        var hint = await IssueAsync(factory, clock);
        if (expired) clock.Advance(TimeSpan.FromHours(2));
        using var response = await client.GetAsync(Request(hint));
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("/interact", response.Headers.Location!.AbsolutePath);
        await AssertTargetsAsync(factory, retired: false);
        await LoginAsync(client, "sid-a");
        using var approved = await ApproveAsync(client, response.Headers.Location);
        Assert.Equal(HttpStatusCode.Found, approved.StatusCode);
        Assert.Equal("https://client.example/done?state=state%20%26%20value", approved.Headers.Location!.OriginalString);
        await AssertTargetsAsync(factory, retired: true);
        using var replay = await ApproveAsync(client, response.Headers.Location);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
    }

    [Fact]
    public async Task Stale_Approval_Cannot_Clear_A_New_Host_Session_Or_Retire_Either_Target() {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero));
        using var factory = Factory(clock);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        var hint = await IssueAsync(factory, clock);
        await LoginAsync(client, "sid-b");
        using var response = await client.GetAsync(Request(hint));
        Assert.Equal("/interact", response.Headers.Location!.AbsolutePath);
        await LoginAsync(client, "sid-c");
        using var approved = await ApproveAsync(client, response.Headers.Location);
        Assert.Equal(HttpStatusCode.BadRequest, approved.StatusCode);
        using var session = JsonDocument.Parse(await client.GetStringAsync("/test/session"));
        Assert.Equal("sid-c", session.RootElement.GetProperty("session_id").GetString());
        await AssertTargetsAsync(factory, retired: false);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("wrong-client")]
    [InlineData("signature")]
    [InlineData("issuer")]
    public async Task BadHint_Has_No_Cookie_Online_Or_Participant_Effects(string kind) {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero));
        using var factory = Factory(clock);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        var hint = await IssueAsync(factory, clock);
        await LoginAsync(client, "sid-a");
        if (kind is "signature" or "issuer") {
            using var scope = factory.Services.CreateScope();
            var sp = scope.ServiceProvider;
            var issuer = sp.GetRequiredService<TokenService<SchemataSecurity>>();
            var options = sp.GetRequiredService<IOptions<SchemataAuthorizationOptions>>().Value;
            await using var signing = await issuer.BeginSigningAsync();
            using var rsa = System.Security.Cryptography.RSA.Create(2048);
            var credentials = kind == "signature"
                ? new Microsoft.IdentityModel.Tokens.SigningCredentials(new Microsoft.IdentityModel.Tokens.RsaSecurityKey(rsa), "RS256")
                : signing.Signing;
            if (kind == "issuer") options.Issuer = "https://foreign.example";
            hint = issuer.CreateToken(signing, credentials,
                [new("sub", "users/alice"), new("aud", "logout-client"), new("client_id", "logout-client"),
                 new("sid", "sid-a"), new(Claims.TokenUse, "id_token")],
                clock.GetUtcNow(), clock.GetUtcNow().AddHours(1));
            options.Issuer = "https://localhost";
        }
        var request = kind == "invalid" ? Request("invalid") : kind == "wrong-client" ? Request(hint) + "&client_id=other" : Request(hint);
        using var response = await client.GetAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Headers.Location);
        using var session = JsonDocument.Parse(await client.GetStringAsync("/test/session"));
        Assert.Equal("sid-a", session.RootElement.GetProperty("session_id").GetString());
        await AssertTargetsAsync(factory, retired: false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoHint_Get_And_Post_Require_Approval_Before_Clearing_The_Host(bool post) {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero));
        using var factory = Factory(clock);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        await IssueAsync(factory, clock);
        await LoginAsync(client, "sid-a");
        using var response = post
            ? await client.PostAsync("/Connect/EndSession", new FormUrlEncodedContent(new Dictionary<string, string>()))
            : await client.GetAsync("/Connect/EndSession");
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        var interaction = Assert.IsType<Uri>(response.Headers.Location);
        Assert.Equal("/interact", interaction.AbsolutePath);
        using (var active = JsonDocument.Parse(await client.GetStringAsync("/test/session"))) {
            Assert.Equal("sid-a", active.RootElement.GetProperty("session_id").GetString());
        }
        await AssertTargetsAsync(factory, retired: false);
        using var approved = await ApproveAsync(client, interaction);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        using var cleared = JsonDocument.Parse(await client.GetStringAsync("/test/session"));
        Assert.Equal(JsonValueKind.Null, cleared.RootElement.GetProperty("subject").ValueKind);
        await AssertTargetsAsync(factory, retired: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Permanent_Only_Expired_Hint_Requires_Confirmation_Or_Structured_Failure(bool noInteraction) {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero));
        using var factory = new WebAppFactory().WithEnvironment("EndSessionOnly").WithServices(services => {
            services.AddSingleton<TimeProvider>(clock);
            services.PostConfigure<SchemataAuthorizationOptions>(o => {
                o.IdTokenLifetime = TimeSpan.FromHours(1);
                if (noInteraction) o.InteractionUri = null;
            });
        });
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        var hint = await IssueAsync(factory, clock);
        using (var scope = factory.Services.CreateScope()) {
            var tokens = scope.ServiceProvider.GetRequiredService<ITokenStore<SchemataToken>>();
            var credentials = new List<SchemataToken>();
            await foreach (var token in tokens.ListBySessionAsync("sid-a")) {
                if (token.Type != Schemata.Security.Skeleton.SecurityConstants.TokenTypes.SessionParticipant) credentials.Add(token);
            }
            foreach (var token in credentials) await tokens.RevokeAsync(token);
            await tokens.RemoveAsync("users/alice", "op-session", "sid-a");
        }
        clock.Advance(TimeSpan.FromHours(2));
        using var response = await client.GetAsync(Request(hint));
        if (noInteraction) {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(OAuthErrors.ServerError, body.RootElement.GetProperty("error").GetString());
            Assert.Null(response.Headers.Location);
        } else {
            Assert.Equal("/interact", response.Headers.Location!.AbsolutePath);
        }
        using var verify = factory.Services.CreateScope();
        var store = verify.ServiceProvider.GetRequiredService<ITokenStore<SchemataToken>>();
        Assert.Equal("applications/logout-client", Assert.Single(await store.ListParticipantsAsync("users/alice", "sid-a")));
        Assert.Equal("applications/logout-client", Assert.Single(await store.ListParticipantsAsync("users/alice", "sid-b")));
        Assert.NotNull(await store.GetAsync("users/alice", "op-session", "sid-b"));
    }

    [Fact]
    public async Task Foreign_User_Confirmation_Logs_Out_Only_The_Approving_Local_Target_Without_Rp_Redirect() {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero));
        using var factory = Factory(clock);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        var hint = await IssueAsync(factory, clock);
        using (var scope = factory.Services.CreateScope()) {
            var sp = scope.ServiceProvider;
            await using (var repository = sp.GetRequiredService<IRepository<SchemataToken>>()) {
                await using var transaction = repository.Begin();
                await sp.GetRequiredService<ITokenStore<SchemataToken>>().EnlistParticipantAsync(
                    transaction, "users/bob", "sid-bob", "applications/logout-client");
                await transaction.CommitAsync();
            }
            await sp.GetRequiredService<IOpSessionService>().EstablishOnlineAsync("users/bob", "sid-bob");
        }
        await LoginAsync(client, "sid-bob", "users/bob");
        using var response = await client.GetAsync(Request(hint));
        Assert.Equal("/interact", response.Headers.Location!.AbsolutePath);
        using var approved = await ApproveAsync(client, response.Headers.Location);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        Assert.Null(approved.Headers.Location);
        await AssertTargetsAsync(factory, retired: false);
        using var verify = factory.Services.CreateScope();
        var tokens = verify.ServiceProvider.GetRequiredService<ITokenStore<SchemataToken>>();
        Assert.Empty(await tokens.ListParticipantsAsync("users/bob", "sid-bob"));
        Assert.Null(await tokens.GetAsync("users/bob", "op-session", "sid-bob"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_Online_Credential_With_Host_Cookie_Logs_Out_Without_An_ActiveReader_Failure(bool expired) {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero));
        using var factory = Factory(clock);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        var hint = await IssueAsync(factory, clock, native: true);
        if (expired) clock.Advance(TimeSpan.FromHours(2));
        await LoginAsync(client, "sid-a");
        using var response = await client.GetAsync(Request(hint));
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("https://client.example/done?state=state%20%26%20value", response.Headers.Location!.OriginalString);
        using var session = JsonDocument.Parse(await client.GetStringAsync("/test/session"));
        Assert.Equal(JsonValueKind.Null, session.RootElement.GetProperty("subject").ValueKind);
        await AssertTargetsAsync(factory, retired: true);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SIDless_Host_Confirmation_Freezes_The_Mirror_And_Rejects_A_Changed_Mirror(bool differentHint, bool stale) {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero));
        using var factory = Factory(clock);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new("https://localhost") });
        var hint = await IssueAsync(factory, clock);
        await LoginAsync(client, "sid-b", sidless: true);
        using var pending = await client.GetAsync(differentHint ? Request(hint) : "/Connect/EndSession");
        Assert.Equal("/interact", pending.Headers.Location!.AbsolutePath);
        using (var saved = factory.Services.CreateScope()) {
            var code = HttpUtility.ParseQueryString(pending.Headers.Location.Query)["code"];
            var decision = await saved.ServiceProvider.GetRequiredService<ITokenStore<SchemataToken>>().FindByReferenceIdAsync(code);
            var payload = JsonSerializer.Deserialize<Schemata.Authorization.Foundation.Handlers.LogoutConfirmationPayload>(
                decision!.Payload!, saved.ServiceProvider.GetRequiredService<IOptions<JsonSerializerOptions>>().Value)!;
            Assert.Equal("users/alice", payload.Target.Subject);
            Assert.Equal("sid-b", payload.Target.SessionId);
        }
        if (stale) await LoginAsync(client, "sid-c", sidless: true);
        using var approved = await ApproveAsync(client, pending.Headers.Location);
        var expected = stale ? HttpStatusCode.BadRequest : differentHint ? HttpStatusCode.Found : HttpStatusCode.OK;
        Assert.True(approved.StatusCode == expected,
            $"Expected {expected}, received {approved.StatusCode}: {await approved.Content.ReadAsStringAsync()}");
        using var verify = factory.Services.CreateScope();
        var tokens = verify.ServiceProvider.GetRequiredService<ITokenStore<SchemataToken>>();
        Assert.Equal("applications/logout-client", Assert.Single(await tokens.ListParticipantsAsync("users/alice", "sid-a")));
        Assert.NotNull(await tokens.GetAsync("users/alice", "op-session", "sid-a"));
        if (stale) {
            Assert.Equal("applications/logout-client", Assert.Single(await tokens.ListParticipantsAsync("users/alice", "sid-b")));
            Assert.NotNull(await tokens.GetAsync("users/alice", "op-session", "sid-b"));
        } else {
            Assert.Empty(await tokens.ListParticipantsAsync("users/alice", "sid-b"));
            Assert.Null(await tokens.GetAsync("users/alice", "op-session", "sid-b"));
        }
        using var session = JsonDocument.Parse(await client.GetStringAsync("/test/session"));
        Assert.Equal(stale ? "users/alice" : null, session.RootElement.GetProperty("subject").GetString());
        using var replay = await ApproveAsync(client, pending.Headers.Location);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Subject_Only_Confirmation_Clears_Unchanged_Cookie_But_Rejects_New_Sid(bool changed) {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero));
        using var factory = Factory(clock);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new("https://localhost") });
        using (var form = new FormUrlEncodedContent(new Dictionary<string, string> {
                   ["subject"] = "users/alice", ["sidless"] = "true", ["subject_only"] = "true" })) {
            using var login = await client.PostAsync("/test/login", form);
            Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);
        }
        using var pending = await client.GetAsync("/Connect/EndSession");
        Assert.Equal("/interact", pending.Headers.Location!.AbsolutePath);
        if (changed) await LoginAsync(client, "new-session");
        using var approved = await ApproveAsync(client, pending.Headers.Location);
        Assert.Equal(changed ? HttpStatusCode.BadRequest : HttpStatusCode.OK, approved.StatusCode);
        using var session = JsonDocument.Parse(await client.GetStringAsync("/test/session"));
        Assert.Equal(changed ? "users/alice" : null, session.RootElement.GetProperty("subject").GetString());
        if (changed) Assert.Equal("new-session", session.RootElement.GetProperty("session_id").GetString());
        using var replay = await ApproveAsync(client, pending.Headers.Location);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
    }

    private static WebAppFactory Factory(FakeTimeProvider clock) => new WebAppFactory().WithEnvironment("Logout").WithServices(services => {
        services.AddSingleton<TimeProvider>(clock);
        services.PostConfigure<SchemataAuthorizationOptions>(o => {
            o.IdTokenLifetime = TimeSpan.FromHours(1);
            o.PairwiseSalt = "logout-test-pairwise-salt";
        });
    });

    private static async Task<string> IssueAsync(WebAppFactory factory, FakeTimeProvider clock, bool native = false, bool backChannel = false) {
        using var scope = factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        if (native) sp.GetRequiredService<IOptions<SchemataAuthorizationOptions>>().Value.AccessTokenLifetime = TimeSpan.FromDays(1);
        await sp.GetRequiredService<IApplicationManager<SchemataApplication>>().CreateAsync(new() {
            Name = "logout-client", ClientId = "logout-client", TokenEndpointAuthMethod = ClientAuthMethods.None,
            PostLogoutRedirectUris = ["https://client.example/done"], GrantTypes = [GrantTypes.AuthorizationCode],
            ResponseTypes = [ResponseTypes.Code], Scope = native ? "openid device_sso" : "openid",
            RedirectUris = ["https://localhost/callback"],
            SubjectType = backChannel ? SubjectTypes.Pairwise : SubjectTypes.Public,
            BackChannelLogoutUri = backChannel ? "https://client.example/backchannel" : null,
        });
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new("sub", "users/alice"), new("sid", "sid-a"), new("client_id", "logout-client")], "host"));
        var properties = new Dictionary<string, string?> {
            [Properties.GrantType] = GrantTypes.AuthorizationCode, [Properties.Scope] = native ? "openid device_sso" : "openid",
            [Properties.SessionId] = "sid-a", [Properties.GrantProfile] = GrantProfiles.OpenIdConnect,
        };
        var tokens = sp.GetRequiredService<ITokenStore<SchemataToken>>();
        var signIn = sp.GetRequiredService<IAuthorizationSignInService>();
        if (native) {
            properties[Properties.ResponseType] = ResponseTypes.Code;
            properties[Properties.RedirectUri] = "https://localhost/callback";
            properties[Properties.ResponseMode] = ResponseModes.Query;
            var callback = await signIn.IssueAsync(principal, properties, AuthorizationSignInResponseKind.Callback);
            var code = (await tokens.FindByReferenceIdAsync(callback.Callback!.Parameters[Parameters.Code]))!;
            var grant = JsonSerializer.Deserialize<AuthorizationGrantContext>(code.GrantContext!, Schemata.Common.SchemataJson.Default)!;
            Assert.Equal(NativeSessionKinds.Online, grant.NativeSessionKind);
            Assert.NotNull(grant.OnlineSessionAuthority);
            properties[Properties.GrantContext] = code.GrantContext;
        }
        var issuance = await signIn.IssueAsync(principal, properties, AuthorizationSignInResponseKind.Token);
        Assert.NotNull(issuance.Token!.IdToken);
        if (!native) await tokens.CreateAsync(new() { Name = "long-lived", Type = TokenTypes.AccessToken, Status = TokenStatuses.Valid,
            Parent = "users/alice", SessionId = "sid-a", Application = "applications/logout-client", ExpireTime = clock.GetUtcNow().AddDays(1).UtcDateTime });
        await using (var repository = sp.GetRequiredService<IRepository<SchemataToken>>()) {
            await using var transaction = repository.Begin();
            await tokens.EnlistParticipantAsync(transaction, "users/alice", "sid-b", "applications/logout-client");
            await transaction.CommitAsync();
        }
        await sp.GetRequiredService<IOpSessionService>().EstablishOnlineAsync("users/alice", "sid-a");
        await sp.GetRequiredService<IOpSessionService>().EstablishOnlineAsync("users/alice", "sid-b");
        return issuance.Token.IdToken!;
    }

    private sealed class CapturingScheduler(ExecutionState state, Exception? error = null) : IScheduler
    {
        public JobContext? Context { get; private set; }
        public int Submissions { get; private set; }

        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task UnscheduleAsync(string job, CancellationToken ct) => Task.CompletedTask;
        public Task UnscheduleAsync(string job, Schemata.Abstractions.Advisors.AdviceContext parent, CancellationToken ct,
                                    ScheduleRevision? expected = null) => Task.CompletedTask;

        public Task<SchemataJobExecution> TriggerAsync<TJobType>(JobContext context, CancellationToken ct)
            where TJobType : class, IScheduledJob {
            Assert.Equal(typeof(BackChannelLogoutJob<SchemataSecurity>), typeof(TJobType));
            Submissions++;
            Context = context;
            if (error is not null) return Task.FromException<SchemataJobExecution>(error);

            var execution = new SchemataJobExecution { State = state, CanonicalName = "operations/notify" };
            context.Execution = execution;
            return Task.FromResult(execution);
        }

        public Task<SchemataJobExecution> TriggerAsync<TJobType>(JobContext context, Schemata.Abstractions.Advisors.AdviceContext parent, CancellationToken ct)
            where TJobType : class, IScheduledJob => TriggerAsync<TJobType>(context, ct);
    }

    private sealed class RelyingParty(HttpStatusCode status) : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://client.example/backchannel", request.RequestUri!.AbsoluteUri);
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new(status);
        }
    }

    private static async Task LoginAsync(HttpClient client, string sid, string subject = "users/alice", bool sidless = false) {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["subject"] = subject, ["sid"] = sid, ["sidless"] = sidless ? "true" : "false" });
        using var response = await client.PostAsync("/test/login", form);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }
    private static string Request(string hint) => "/Connect/EndSession?id_token_hint=" + Uri.EscapeDataString(hint) + "&post_logout_redirect_uri=https%3A%2F%2Fclient.example%2Fdone&state=state%20%26%20value";
    private static Task<HttpResponseMessage> ApproveAsync(HttpClient client, Uri uri, CancellationToken ct = default) {
        var query = HttpUtility.ParseQueryString(uri.Query);
        return client.PostAsync("/Connect/Interact", new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = query["code"]!, ["code_type"] = query["code_type"]! }), ct);
    }

    private static void AssertLogoutCookies(HttpResponseMessage response) {
        var cookies = response.Headers.GetValues("Set-Cookie").ToArray();
        Assert.Equal([
            ".AspNetCore.Identity.Application=",
            "schemata.opstate.sid=",
            "schemata.opstate",
        ], cookies.Select(cookie => cookie.StartsWith("schemata.opstate=", StringComparison.Ordinal)
            ? "schemata.opstate"
            : cookie.Split(';')[0]).ToArray());
        Assert.All(cookies.Take(2), cookie => Assert.Contains("expires=Thu, 01 Jan 1970", cookie, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task AssertLogoutErrorAsync(HttpResponseMessage response) {
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Null(response.Headers.Location);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(OAuthErrors.ServerError, error.GetProperty("error").GetString());
    }

    private static async Task AssertTargetsAsync(WebAppFactory factory, bool retired, bool? invalidated = null) {
        using var scope = factory.Services.CreateScope();
        var tokens = scope.ServiceProvider.GetRequiredService<ITokenStore<SchemataToken>>();
        Assert.Equal(retired, (await tokens.ListParticipantsAsync("users/alice", "sid-a")).Count == 0);
        Assert.Equal("applications/logout-client", Assert.Single(await tokens.ListParticipantsAsync("users/alice", "sid-b")));
        Assert.Equal(invalidated ?? retired, await tokens.GetAsync("users/alice", "op-session", "sid-a") is null);
        Assert.NotNull(await tokens.GetAsync("users/alice", "op-session", "sid-b"));
    }

    private sealed class CookieOutcomeEndpoint(bool embed) : EndSessionEndpoint
    {
        private static readonly BrowserSessionOperation Explicit = new(BrowserSessionOperationKind.SetState, State: "explicit");
        private readonly AuthorizationResult _shared = AuthorizationResult.Redirect("https://client.example/done")
            .WithBrowserOutcome([Explicit], null);

        public string? CollectedState { get; private set; }

        public override Task<AuthorizationResult> HandleAsync(
            EndSessionRequest request, ClaimsPrincipal principal, AdviceContext parent,
            CancellationToken ct, IBrowserSessionContext? browser = null) {
            if (request.State is null) return Task.FromResult(AuthorizationResult.Content(null));
            if (request.State == "explicit") return Task.FromResult(_shared);

            var execution = Assert.IsType<BrowserSessionExecution>(browser);
            var mirror = Assert.IsAssignableFrom<IBrowserSessionMirror>(execution.Mirror);
            if (request.State == "reuse") {
                CollectedState = mirror.GetOrCreateState();
                return Task.FromResult(_shared);
            }

            mirror.Clear(null, null);
            CollectedState = mirror.GetOrCreateState();
            IReadOnlyList<BrowserSessionOperation> collected = embed ? execution.Operations : [];
            BrowserSessionOperation[] operations = [
                .. collected,
                new(BrowserSessionOperationKind.Clear, State: CollectedState),
                new(BrowserSessionOperationKind.Persist, "replacement", "users/alice", CollectedState),
                Explicit,
                new(BrowserSessionOperationKind.Clear),
            ];
            if (request.State == "fail") {
                throw new OAuthException(OAuthErrors.ServerError, Schemata.Abstractions.SchemataResources.INTERNAL, code: 500)
                    .WithBrowserOutcome(operations, null);
            }

            return Task.FromResult(_shared.WithBrowserOutcome(operations, null));
        }
    }
}
