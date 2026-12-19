using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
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
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.LinqToDB;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Security.Foundation.Stores;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Integration.Tests;

[Trait("Category", "Integration")]
public class TokenLifecycleShould
{
    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData(false, TokenStatuses.Redeemed)]
    [InlineData(true, TokenStatuses.Redeemed)]
    [InlineData(false, TokenStatuses.Revoked)]
    [InlineData(true, TokenStatuses.Revoked)]
    public async Task Fresh_Terminal_Decision_Cannot_Be_Redeemed_Or_Mutate_Its_Stamp(bool linq, string status) {
        await using var host = await Host.CreateAsync(linq);
        using var scope = host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>();
        await store.CreateAsync(new() { Name = "decision", ReferenceId = "decision", Status = status, Type = TokenTypes.Logout });
        var current = (await store.FindByReferenceIdAsync("decision"))!;
        var stamp = current.Timestamp;
        Assert.False(await store.TryRedeemAsync(current));
        var unchanged = (await store.FindByReferenceIdAsync("decision"))!;
        Assert.Equal(status, unchanged.Status);
        Assert.Equal(stamp, unchanged.Timestamp);
        await store.CreateAsync(new() { Name = "next", ReferenceId = "next", Status = TokenStatuses.Valid });
        Assert.True(await store.TryRedeemAsync((await store.FindByReferenceIdAsync("next"))!));
    }

    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Same_Scope_And_Consent_Managers_Observe_Detached_Updates(bool linq) {
        await using var host = await Host.CreateAsync(linq);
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
    [Trait("Layer", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Same_Manager_Reads_Detached_Update_Metadata_And_Durable_Stamp(bool linq) {
        await using var host = await Host.CreateAsync(linq);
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

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Replay_Revokes_Family_And_Grant_And_Allows_The_Next_Operation(bool linq, bool race) {
        await using var host = await Host.CreateAsync(linq);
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

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Family_Exits_And_Publication_Rollback_Leave_One_Store_Usable(bool linq) {
        await using var host = await Host.CreateAsync(linq);
        using var scope = host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>();
        Assert.False(await store.InvalidateFamilyAsync("missing"));
        Assert.False(await store.PublishFamilyAsync("missing", [new() { Name = "missing-member" }], false));
        var failure = new IOException("publication failed");
        var caught = await Assert.ThrowsAsync<IOException>(() => store.PublishFamilyAsync("rolled-back",
            [new() { Name = "rolled-back-member", Family = "rolled-back" }], true,
            beforeCommit: (_, _) => Task.FromException(failure)));
        Assert.Same(failure, caught);
        Assert.Null(await store.FindByNameAsync("rolled-back-member"));
        Assert.False(await store.IsFamilyActiveAsync("rolled-back"));
        await store.CreateAsync(new() { Name = "collision", ReferenceId = "collision" });
        await Assert.ThrowsAsync<AlreadyExistsException>(() => store.PublishFamilyAsync("collision-family",
            [new() { Name = "collision-member", ReferenceId = "collision" }], true));
        Assert.False(await store.IsFamilyActiveAsync("collision-family"));
        Assert.Null(await store.FindByNameAsync("collision-member"));
        Assert.True(await store.PublishFamilyAsync("live", [new() { Name = "member", Family = "live", Status = TokenStatuses.Valid }], true));
        var liveMarker = await scope.ServiceProvider.GetRequiredService<IRepository<SchemataToken>>()
            .SingleOrDefaultAsync(q => q.Where(t => t.FamilyKey == "live"));
        Assert.NotNull(liveMarker);
        Assert.StartsWith("resource-", liveMarker.Name);
        Assert.True(await store.InvalidateFamilyAsync("live"));
        Assert.True(await store.InvalidateFamilyAsync("live"));
        Assert.False(await store.PublishFamilyAsync("live", [new() { Name = "rejected-member" }], false));
        await store.SetAsync("users/user", "slot", "key", "first", null);
        await store.SetAsync("users/user", "slot", "key", "second", null);
        Assert.Equal("second", (await store.GetAsync("users/user", "slot", "key"))!.Value);
        await store.RemoveAsync("users/user", "slot", "key");
        Assert.Null(await store.GetAsync("users/user", "slot", "key"));
        using var verify = host.Services.CreateScope();
        var rows = await verify.ServiceProvider.GetRequiredService<IRepository<SchemataToken>>().ListAsync(q => q).ToListAsync();
        Assert.Equal(Schemata.Security.Skeleton.SecurityConstants.Statuses.FamilyInvalidated,
            Assert.Single(rows, t => t.FamilyKey == "live").Status);
        Assert.Equal(TokenStatuses.Revoked, Assert.Single(rows, t => t.Name == "member").Status);
        Assert.DoesNotContain(rows, t => t.FamilyKey == "rolled-back" || t.Name == "rejected-member");
    }

    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Participant_And_Credential_Roll_Back_Together_When_Publication_Fails(bool linq) {
        await using var host = await Host.CreateAsync(linq);
        using var scope = host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>();
        await store.CreateAsync(new() { Name = "occupied", ReferenceId = "existing", Status = TokenStatuses.Valid });

        var failure = new IOException("participant publication failed");
        var caught = await Assert.ThrowsAsync<IOException>(() => store.CreateAsync(new() {
            Name = "candidate", ReferenceId = "rejected", Parent = "users/participant", SessionId = "sid-1",
            Application = "applications/client", Type = TokenTypes.AccessToken, Status = TokenStatuses.Valid,
        }, beforeCommit: async (transaction, ct) => {
            await store.EnlistParticipantAsync(transaction, "users/participant", "sid-1", "applications/client", ct);
            await using var repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataToken>>();
            repository.Join(transaction);
            await repository.AddAsync(new() { Name = "colliding-write", ReferenceId = "colliding", Status = TokenStatuses.Valid }, ct);
            await Task.FromException(failure);
        }));
        Assert.Same(failure, caught);

        using var verify = host.Services.CreateScope();
        var persisted = verify.ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>();
        Assert.NotNull(await persisted.FindByReferenceIdAsync("existing"));
        Assert.Null(await persisted.FindByReferenceIdAsync("rejected"));
        Assert.Null(await persisted.FindByReferenceIdAsync("colliding"));
        Assert.Empty(await persisted.ListParticipantsAsync("users/participant", "sid-1"));
    }

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Family_Rotation_Loser_Revokes_The_Winner_Then_Continues(bool linq) {
        await using var host = await Host.CreateAsync(linq);
        using var scope = host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>();
        Assert.True(await store.PublishFamilyAsync("rotation", [new() {
            Name = "predecessor", ReferenceId = "predecessor", Family = "rotation", Status = TokenStatuses.Valid,
        }], true));
        var stale = (await store.FindByReferenceIdAsync("predecessor"))!;
        using (var winnerScope = host.Services.CreateScope()) {
            var winner = winnerScope.ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>();
            Assert.True(await winner.RotateFamilyAsync((await winner.FindByReferenceIdAsync("predecessor"))!, [new() {
                Name = "winner", ReferenceId = "winner", Family = "rotation", Status = TokenStatuses.Valid,
            }]));
        }
        Assert.False(await store.RotateFamilyAsync(stale, [new() {
            Name = "loser", ReferenceId = "loser", Family = "rotation", Status = TokenStatuses.Valid,
        }]));
        Assert.False(await store.IsFamilyActiveAsync("rotation"));
        var winnerRow = await store.FindByReferenceIdAsync("winner");
        Assert.NotNull(winnerRow);
        Assert.Equal("winner", winnerRow.Name);
        Assert.Equal(TokenStatuses.Revoked, winnerRow.Status);
        Assert.Null(await store.FindByReferenceIdAsync("loser"));
        await store.CreateAsync(new() { Name = "independent", ReferenceId = "independent", Status = TokenStatuses.Valid });
        Assert.True(await store.TryRedeemAsync((await store.FindByReferenceIdAsync("independent"))!));
        Assert.Equal(TokenStatuses.Redeemed, (await store.FindByReferenceIdAsync("independent"))!.Status);
    }

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Security_Publication_Rollback_Then_Create_Update_Delete_Uses_One_Store(bool linq) {
        await using var host = await Host.CreateAsync(linq);
        using var scope = host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<SecurityStore<SchemataSecurity>>();
        await Assert.ThrowsAsync<IOException>(() => store.CreateAsync(new() { Name = "failed" },
            beforeCommit: (_, _) => Task.FromException(new IOException("failed"))));
        Assert.Null(await store.FindByCanonicalNameAsync("securities/failed"));
        var security = (await store.CreateAsync(new() { Name = "secret", Value = "old" }))!;
        security.Value = "new";
        await store.UpdateAsync(security, beforeCommit: (_, _) => Task.CompletedTask);
        Assert.Equal("new", (await store.FindByCanonicalNameAsync(security.CanonicalName))!.Value);
        await store.DeleteAsync(security);
        Assert.Null(await store.FindByCanonicalNameAsync(security.CanonicalName));
    }

    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Participant_Write_Veto_Rolls_Back_The_Credential_Publication(bool linq, bool revalidate) {
        var veto = new ParticipantVeto();
        await using var host = await Host.CreateAsync(linq, services => {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IRepositoryAddAdvisor<SchemataToken>>(veto));
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IRepositoryUpdateAdvisor<SchemataToken>>(veto));
        });
        if (revalidate) {
            using var seed = host.Services.CreateScope();
            var repository = seed.ServiceProvider.GetRequiredService<IRepository<SchemataToken>>();
            await repository.AddAsync(new() {
                Name = "retired", Parent = "users/veto", Provider = Schemata.Security.Skeleton.SecurityConstants.TokenTypes.SessionParticipant,
                Key = "sid-1\u001eapplications/client", SessionId = "sid-1", Application = "applications/client",
                Type = Schemata.Security.Skeleton.SecurityConstants.TokenTypes.SessionParticipant, Status = TokenStatuses.Revoked,
            });
            await repository.CommitAsync();
        }
        veto.Enabled = true;
        using var scope = host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>();
        await Assert.ThrowsAsync<FailedPreconditionException>(() => store.CreateAsync(new() {
            Name = "rejected", ReferenceId = "rejected", Status = TokenStatuses.Valid,
        }, beforeCommit: (transaction, ct) => store.EnlistParticipantAsync(
            transaction, "users/veto", "sid-1", "applications/client", ct)));

        using var verify = host.Services.CreateScope();
        var persisted = verify.ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>();
        Assert.Null(await persisted.FindByReferenceIdAsync("rejected"));
        Assert.Empty(await persisted.ListParticipantsAsync("users/veto", "sid-1"));
        if (revalidate) {
            Assert.Equal(TokenStatuses.Revoked, (await persisted.GetAsync(
                "users/veto", Schemata.Security.Skeleton.SecurityConstants.TokenTypes.SessionParticipant, "sid-1\u001eapplications/client"))!.Status);
        }
    }

    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejected_Online_Session_Removal_Preserves_Authority_And_Participation(bool linq) {
        const string subject = "users/veto";
        const string app = "applications/client";
        const string session = "sid-veto";
        var veto = new OnlineSessionRemovalVeto();
        var notifier = new RecordingLogoutNotifier();
        await using var host = await Host.CreateAsync(linq, services => {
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

        var failure = await Assert.ThrowsAsync<OAuthException>(() => logout.LogoutAsync(null, subject, session));

        Assert.Equal(OAuthErrors.ServerError, failure.Status);
        Assert.True(await sessions.ValidateOnlineAsync(subject, session, generation));
        Assert.Single(await tokens.ListParticipantsAsync(subject, session));
        Assert.Empty(notifier.Sent);

        veto.Enabled = false;
        await logout.LogoutAsync(null, subject, session);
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

        public Task DispatchAsync(LogoutNotificationSnapshot snapshot, CancellationToken ct) {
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

    private sealed class ParticipantVeto : IRepositoryAddAdvisor<SchemataToken>, IRepositoryUpdateAdvisor<SchemataToken>
    {
        public bool Enabled { get; set; }
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(
            AdviceContext context, IRepository<SchemataToken> repository, SchemataToken entity, MutationOptions options, CancellationToken ct) {
            return Task.FromResult(Enabled && entity.Type == Schemata.Security.Skeleton.SecurityConstants.TokenTypes.SessionParticipant
                ? AdviseResult.Block : AdviseResult.Continue);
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

    public sealed class Context(DbContextOptions<Context> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) {
            model.Entity<SchemataToken>();
            model.Entity<SchemataSecurity>();
            model.Entity<SchemataScope>();
            model.Entity<SchemataApplication>();
            model.Entity<SchemataAuthorization>();
        }
    }

    public sealed class Connection(DataOptions options) : DataConnection(options);

    internal sealed class Host(ServiceProvider services, string path) : IAsyncDisposable
    {
        public ServiceProvider Services => services;
        public static async Task<Host> CreateAsync(bool linq, Action<IServiceCollection>? configure = null) {
            var path = Path.Combine(Path.GetTempPath(), $"schemata-token-lifecycle-{Guid.NewGuid():N}.db");
            var services = new ServiceCollection();
            if (linq) {
                var schema = new MappingSchema();
                schema.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());
                var options = new DataOptions().UseSQLite($"Data Source={path};Pooling=False").UseMappingSchema(schema);
                services.AddSingleton<Func<Connection>>(_ => () => new(options));
                using var db = new Connection(options);
                db.CreateTable<SchemataToken>();
                db.Execute("CREATE UNIQUE INDEX TokenReference ON SchemataTokens (ReferenceId)");
                db.Execute("CREATE UNIQUE INDEX TokenFamily ON SchemataTokens (FamilyKey)");
                db.Execute("CREATE UNIQUE INDEX TokenName ON SchemataTokens (Name)");
                db.Execute("CREATE UNIQUE INDEX TokenSlot ON SchemataTokens (Parent, Provider, Key)");
                db.CreateTable<SchemataSecurity>();
                db.CreateTable<SchemataScope>();
                db.CreateTable<SchemataApplication>();
                db.CreateTable<SchemataAuthorization>();
            } else {
                services.AddDbContextFactory<Context>(o => o.UseSqlite($"Data Source={path};Pooling=False")
                    .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            }
            Register<SchemataToken>(services, linq);
            Register<SchemataSecurity>(services, linq);
            Register<SchemataScope>(services, linq);
            Register<SchemataApplication>(services, linq);
            Register<SchemataAuthorization>(services, linq);
            TestResourceTypeResolver.AddResourceTypeResolver(services,
                typeof(TestSubject), typeof(SchemataApplication), typeof(SchemataAuthorization),
                typeof(SchemataScope), typeof(SchemataToken), typeof(SchemataSecurity));
            services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IRepositoryAddAdvisor<>), typeof(ResourceNameAdvisor<>)));
            services.AddSingleton(TimeProvider.System);
            services.AddScoped<RepositoryTokenStore<SchemataToken>>();
            services.AddScoped<ITokenStore<SchemataToken>>(sp => sp.GetRequiredService<RepositoryTokenStore<SchemataToken>>());
            services.AddScoped<SecurityStore<SchemataSecurity>>();
            services.AddScoped<IApplicationManager<SchemataApplication>, SchemataApplicationManager<SchemataApplication, SchemataAuthorization>>();
            services.AddScoped<IClientAuthentication<SchemataApplication>, NoneAuthentication<SchemataApplication>>();
            services.AddScoped<IClientAuthenticationService<SchemataApplication>, ClientAuthenticationService<SchemataApplication>>();
            services.AddScoped<ClientAssertionChannel>();
            services.AddSingleton(Options.Create(new SchemataAuthorizationOptions()));
            services.AddSingleton(Options.Create(new CodeFlowOptions()));
            services.AddSingleton(Options.Create(new JsonSerializerOptions()));
            services.AddScoped<AuthorizationCodeHandler<SchemataApplication, SchemataToken>>();
            services.TryAddEnumerable(ServiceDescriptor.Scoped<ICodeExchangeAdvisor<SchemataApplication>, AdviceCodeExchangeValidation<SchemataApplication, SchemataToken>>());
            services.AddScoped<RaceExchange>();
            services.AddScoped<ICodeExchangeAdvisor<SchemataApplication>>(sp => sp.GetRequiredService<RaceExchange>());
            configure?.Invoke(services);
            var root = services.BuildServiceProvider();
            if (!linq) {
                await using var db = await root.GetRequiredService<IDbContextFactory<Context>>().CreateDbContextAsync();
                await db.Database.EnsureCreatedAsync();
            }
            return new(root, path);
        }
        private static void Register<T>(IServiceCollection services, bool linq) where T : class {
            if (linq) services.AddRepository<T, LinqToDbRepository<Connection, T>>();
            else services.AddRepository<T, EfCoreRepository<Context, T>>();
        }
        public async ValueTask DisposeAsync() {
            await services.DisposeAsync();
            File.Delete(path);
        }
    }
}
