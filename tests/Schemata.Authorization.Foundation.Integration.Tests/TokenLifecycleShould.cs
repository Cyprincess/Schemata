using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Foundation.Managers;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Security.Foundation.Stores;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Integration")]
public class TokenLifecycleShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Same_Scope_And_Consent_Managers_Observe_Detached_Updates(bool linq) {
        await using var host = await AuthorizationStoreHost.CreateAsync(linq);
        using var scope = host.Services.CreateScope();
        var services = scope.ServiceProvider;
        var scopes = new SchemataScopeManager<SchemataScope>(services, services.GetRequiredService<IResourceMutation<SchemataScope>>());
        await scopes.CreateAsync(new() { Name = "coherent", DisplayName = "before" });
        var oldScope = (await scopes.FindByNameAsync("coherent"))!;
        SchemataScope detached;
        await using (var repository = services.GetRequiredService<IRepository<SchemataScope>>())
            detached = (await repository.SingleOrDefaultAsync(q => q.Where(row => row.Name == "coherent")))!;
        detached.DisplayName = "after";
        await scopes.UpdateAsync(detached);
        Assert.Equal("after", (await scopes.FindByNameAsync("coherent"))!.DisplayName);
        Assert.Equal(detached.Timestamp, Assert.Single(await scopes.ListAsync().ToListAsync()).Timestamp);
        Assert.NotEqual(oldScope.Timestamp, detached.Timestamp);
        var applications = services.GetRequiredService<IApplicationManager<SchemataApplication>>();
        var application = (await applications.CreateAsync(new() { Name = "consent-client", ClientId = "consent-client" }))!;
        var manager = new SchemataAuthorizationManager<SchemataAuthorization, SchemataApplication>(applications,
            services.GetRequiredService<IResourceMutation<SchemataAuthorization>>(), services);
        var grant = (await manager.CreateAsync(new() { Name = "consent", Subject = "users/coherent", Application = application.CanonicalName,
            Status = TokenStatuses.Valid }))!;
        var oldGrant = Assert.Single(await manager.ListAsync(grant.Subject, grant.Application).ToListAsync());
        SchemataAuthorization current;
        await using (var repository = services.GetRequiredService<IRepository<SchemataAuthorization>>())
            current = (await repository.SingleOrDefaultAsync(q => q.Where(row => row.Uid == grant.Uid)))!;
        await manager.RevokeAsync(current);
        var updated = Assert.Single(await manager.ListAsync(grant.Subject, grant.Application).ToListAsync());
        Assert.Equal(TokenStatuses.Revoked, updated.Status);
        Assert.Equal(current.Timestamp, updated.Timestamp);
        Assert.NotEqual(oldGrant.Timestamp, updated.Timestamp);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Same_Manager_Reads_Detached_Update_Metadata_And_Durable_Stamp(bool linq) {
        await using var host = await AuthorizationStoreHost.CreateAsync(linq);
        using var scope = host.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<IApplicationManager<SchemataApplication>>();
        await manager.CreateAsync(new() { Name = "coherent", ClientId = "coherent", ClientName = "before" });
        var original = await manager.FindByClientIdAsync("coherent");
        Assert.NotNull(original);
        SchemataApplication current;
        using (var reader = host.Services.CreateScope()) {
            current = (await reader.ServiceProvider.GetRequiredService<IRepository<SchemataApplication>>()
                .SingleOrDefaultAsync(q => q.Where(a => a.ClientId == "coherent")))!;
        }
        current.ClientName = "after";
        await manager.UpdateAsync(current);
        var found = await manager.FindByClientIdAsync("coherent");
        var listed = Assert.Single(await manager.ListAsync(q => q.Where(a => a.ClientId == "coherent")).ToListAsync());
        Assert.Equal("after", found!.ClientName);
        Assert.Equal("after", listed.ClientName);
        Assert.Equal(current.Timestamp, found.Timestamp);
        Assert.Equal(current.Timestamp, listed.Timestamp);
        Assert.NotEqual(original.Timestamp, found.Timestamp);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Replay_Revokes_Family_And_Grant_And_Allows_The_Next_Operation(bool linq, bool race) {
        await using var host = await AuthorizationStoreHost.CreateAsync(linq, services => {
            services.AddScoped<RaceExchange>();
            services.AddScoped<ICodeExchangeAdvisor<SchemataApplication>>(sp => sp.GetRequiredService<RaceExchange>());
        });
        using var scope = host.Services.CreateScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<RepositoryTokenStore<SchemataToken>>();
        var application = new SchemataApplication {
            Name = "client", ClientId = "client", TokenEndpointAuthMethod = ClientAuthMethods.None,
        };
        var applications = services.GetRequiredService<IApplicationManager<SchemataApplication>>();
        await applications.CreateAsync(application);
        var grant = new SchemataAuthorization { Name = "grant", Application = application.CanonicalName, Status = TokenStatuses.Valid };
        await services.GetRequiredService<IResourceMutation<SchemataAuthorization>>().CreateAsync(grant);
        var refresh = new SchemataToken {
            Name = "refresh", ReferenceId = "refresh", Type = TokenTypes.RefreshToken,
            Status = TokenStatuses.Valid, Family = "family", Authorization = grant.CanonicalName,
        };
        Assert.True(await store.PublishFamilyAsync("family", [refresh], true,
            beforeCommit: (transaction, ct) => applications.EnlistTokenPublicationAsync(transaction, [refresh], ct)));
        var marker = await services.GetRequiredService<IRepository<SchemataToken>>()
            .SingleOrDefaultAsync(q => q.Where(t => t.FamilyKey == "family"));
        Assert.NotNull(marker);
        Assert.StartsWith("resource-", marker.Name);
        Assert.Equal("tokens/" + marker.Name, marker.CanonicalName);
        var access = new SchemataToken {
            Name = "access", ReferenceId = "access", Type = TokenTypes.AccessToken,
            Status = TokenStatuses.Valid, Authorization = grant.CanonicalName,
        };
        await store.CreateAsync(access);
        var code = new SchemataToken {
            Name = "code", ReferenceId = "code", Type = TokenTypes.AuthorizationCode,
            Status = race ? TokenStatuses.Valid : TokenStatuses.Redeemed,
            Parent = "users/user", Application = application.CanonicalName,
            Family = "family", Authorization = grant.CanonicalName,
            Payload = JsonSerializer.Serialize(new {
                Request = new AuthorizeRequest { ClientId = "client", RedirectUri = "https://client.example/cb" },
                Grant = new AuthorizationGrantContext { Subject = "users/user", SubjectKind = GrantSubjectKinds.EndUser },
            }),
        };
        await store.CreateAsync(code);
        await using var appRepository = services.GetRequiredService<IRepository<SchemataApplication>>();
        var stamp = (await appRepository.SingleOrDefaultAsync(q => q.Where(a => a.Name == "client")))!.Timestamp;
        if (race) {
            services.GetRequiredService<RaceExchange>().Run = async () => {
                using var winner = host.Services.CreateScope();
                var tokens = winner.ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>();
                Assert.True(await tokens.TryRedeemAsync((await tokens.FindByReferenceIdAsync("code"))!));
            };
        }
        var advice = new AdviceContext(services);
        var handler = services.GetRequiredService<AuthorizationCodeHandler<SchemataApplication, SchemataToken>>();
        var error = await Assert.ThrowsAsync<OAuthException>(() => handler.HandleAsync(new TokenRequest {
            Code = "code", ClientId = "client", RedirectUri = "https://client.example/cb",
        }, null, null,advice,  CancellationToken.None));
        Assert.Equal(OAuthErrors.InvalidGrant, error.Status);
        Assert.False(await store.IsFamilyActiveAsync("family"));
        Assert.Equal(TokenStatuses.Revoked, (await store.FindByReferenceIdAsync("refresh"))!.Status);
        Assert.Equal(TokenStatuses.Revoked, (await store.FindByReferenceIdAsync("access"))!.Status);
        Assert.Equal(TokenStatuses.Revoked, (await store.FindByReferenceIdAsync("code"))!.Status);
        var next = new SchemataToken { Name = "next", ReferenceId = "next", Status = TokenStatuses.Valid };
        await store.CreateAsync(next);
        Assert.True(await store.TryRedeemAsync((await store.FindByReferenceIdAsync("next"))!));
        using var verify = host.Services.CreateScope();
        var persisted = await verify.ServiceProvider.GetRequiredService<IRepository<SchemataToken>>()
            .ListAsync(q => q.Where(t => t.Authorization == grant.CanonicalName)).ToListAsync();
        Assert.Equal(3, persisted.Count);
        Assert.All(persisted, token => Assert.Equal(TokenStatuses.Revoked, token.Status));
        Assert.Equal(TokenStatuses.Redeemed, (await verify.ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>()
            .FindByReferenceIdAsync("next"))!.Status);
        Assert.Equal(stamp, (await verify.ServiceProvider.GetRequiredService<IRepository<SchemataApplication>>()
            .SingleOrDefaultAsync(q => q.Where(a => a.Name == "client")))!.Timestamp);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejected_Online_Session_Removal_Preserves_Authority_And_Participation(bool linq) {
        const string subject = "users/veto";
        const string app = "applications/client";
        const string session = "sid-veto";
        var veto = new OnlineSessionRemovalVeto();
        var notifier = new RecordingLogoutNotifier();
        await using var host = await AuthorizationStoreHost.CreateAsync(linq, services => {
            services.AddSingleton<IRepositoryRemoveAdvisor<SchemataToken>>(veto);
            services.AddSingleton<ILogoutNotifier>(notifier);
        });
        using var scope = host.Services.CreateScope();
        var services = scope.ServiceProvider;
        var tokens = services.GetRequiredService<ITokenStore<SchemataToken>>();
        var sessions = new DefaultOpSessionService<SchemataToken>(
            services.GetRequiredService<IOptions<SchemataAuthorizationOptions>>(), tokens: tokens);
        var logout = new DefaultOpLogoutService<SchemataToken>(
            sessions, tokens, services, NullLogger<DefaultOpLogoutService<SchemataToken>>.Instance);
        var generation = await sessions.EstablishOnlineAsync(subject, session);
        Assert.NotNull(generation);
        await using (var repository = services.GetRequiredService<IRepository<SchemataToken>>()) {
            await using var transaction = repository.Begin();
            await tokens.EnlistParticipantAsync(transaction, subject, session, app);
            await transaction.CommitAsync();
        }

        var failure = await Assert.ThrowsAsync<OAuthException>(() => logout.LogoutAsync(
            null, subject, session, new AdviceContext(services)));

        Assert.Equal(OAuthErrors.ServerError, failure.Status);
        Assert.True(await sessions.ValidateOnlineAsync(subject, session, generation));
        Assert.Single(await tokens.ListParticipantsAsync(subject, session));
        Assert.Empty(notifier.Sent);

        veto.Enabled = false;
        await logout.LogoutAsync(null, subject, session, new AdviceContext(services));
        Assert.False(await sessions.ValidateOnlineAsync(subject, session, generation));
        Assert.Empty(await tokens.ListParticipantsAsync(subject, session));
        Assert.Equal("https://client.example/logout", Assert.Single(notifier.Sent));

        await sessions.InvalidateAsync(null, subject, session);
        Assert.False(await sessions.ValidateOnlineAsync(subject, session, generation));
    }

    private sealed class RecordingLogoutNotifier : ILogoutNotifier
    {
        public List<string> Sent { get; } = [];

        public Task<LogoutNotificationSnapshot> PrepareAsync(string? subject, string? session, CancellationToken ct) {
            return Task.FromResult(new LogoutNotificationSnapshot(["https://client.example/logout"], []));
        }

        public Task DispatchAsync(LogoutNotificationSnapshot snapshot, AdviceContext parent, CancellationToken ct) {
            Sent.AddRange(snapshot.FrontChannelUris);
            return Task.CompletedTask;
        }
    }

    private sealed class OnlineSessionRemovalVeto : IRepositoryRemoveAdvisor<SchemataToken>
    {
        public bool Enabled { get; set; } = true;
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(
            AdviceContext context, IRepository<SchemataToken> repository, SchemataToken entity,
            MutationOptions options, CancellationToken ct) {
            return Task.FromResult(Enabled && entity.Provider == "op-session" ? AdviseResult.Block : AdviseResult.Continue);
        }
    }

    public sealed class RaceExchange : ICodeExchangeAdvisor<SchemataApplication>
    {
        public Func<Task>? Run { get; set; }
        public int Order => AdviceCodeExchangeValidation.DefaultOrder + 1;
        public async Task<AdviseResult> AdviseAsync(AdviceContext ctx, CodeExchangeContext<SchemataApplication> exchange, CancellationToken ct) {
            if (Run is { } run) {
                Run = null;
                await run();
            }
            return AdviseResult.Continue;
        }
    }

}
