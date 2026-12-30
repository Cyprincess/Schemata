using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Security.Foundation.Stores;
using Schemata.Security.Skeleton.Entities;
using Xunit;
using static Schemata.Security.Skeleton.SecurityConstants;

namespace Schemata.Security.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class SecurityStoreLifecycleShould
{
    [Theory]
    [InlineData(false, Statuses.Redeemed)]
    [InlineData(true, Statuses.Redeemed)]
    [InlineData(false, Statuses.Revoked)]
    [InlineData(true, Statuses.Revoked)]
    public async Task Fresh_Terminal_Decision_Cannot_Be_Redeemed_Or_Mutate_Its_Stamp(bool linq, string status) {
        await using var host = await RepositoryTokenStoreIntegrationShould.VetoHost.CreateAsync(linq);
        using var scope = host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>();
        await store.CreateAsync(new() { Name = "decision", ReferenceId = "decision", Status = status, Type = "urn:schemata:authorization:token-type:logout" });
        var current = (await store.FindByReferenceIdAsync("decision"))!;
        var stamp = current.Timestamp;
        Assert.False(await store.TryRedeemAsync(current));
        var unchanged = (await store.FindByReferenceIdAsync("decision"))!;
        Assert.Equal(status, unchanged.Status);
        Assert.Equal(stamp, unchanged.Timestamp);
        await store.CreateAsync(new() { Name = "next", ReferenceId = "next", Status = Statuses.Valid });
        Assert.True(await store.TryRedeemAsync((await store.FindByReferenceIdAsync("next"))!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Family_Exits_And_Publication_Rollback_Leave_One_Store_Usable(bool linq) {
        await using var host = await RepositoryTokenStoreIntegrationShould.VetoHost.CreateAsync(linq);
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
        Assert.True(await store.PublishFamilyAsync("live", [new() { Name = "member", Family = "live", Status = Statuses.Valid }], true));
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
        Assert.Equal(Statuses.FamilyInvalidated,
            Assert.Single(rows, t => t.FamilyKey == "live").Status);
        Assert.Equal(Statuses.Revoked, Assert.Single(rows, t => t.Name == "member").Status);
        Assert.DoesNotContain(rows, t => t.FamilyKey == "rolled-back" || t.Name == "rejected-member");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Participant_And_Credential_Roll_Back_Together_When_Publication_Fails(bool linq) {
        await using var host = await RepositoryTokenStoreIntegrationShould.VetoHost.CreateAsync(linq);
        using var scope = host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>();
        await store.CreateAsync(new() { Name = "occupied", ReferenceId = "existing", Status = Statuses.Valid });

        var failure = new IOException("participant publication failed");
        var caught = await Assert.ThrowsAsync<IOException>(() => store.CreateAsync(new() {
            Name = "candidate", ReferenceId = "rejected", Parent = "users/participant", SessionId = "sid-1",
            Application = "applications/client", Type = "access_token", Status = Statuses.Valid,
        }, beforeCommit: async (transaction, ct) => {
            await store.EnlistParticipantAsync(transaction, "users/participant", "sid-1", "applications/client", ct);
            await using var repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataToken>>();
            repository.Join(transaction);
            await repository.AddAsync(new() { Name = "colliding-write", ReferenceId = "colliding", Status = Statuses.Valid }, ct);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Family_Rotation_Loser_Revokes_The_Winner_Then_Continues(bool linq) {
        await using var host = await RepositoryTokenStoreIntegrationShould.VetoHost.CreateAsync(linq);
        using var scope = host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>();
        Assert.True(await store.PublishFamilyAsync("rotation", [new() {
            Name = "predecessor", ReferenceId = "predecessor", Family = "rotation", Status = Statuses.Valid,
        }], true));
        var stale = (await store.FindByReferenceIdAsync("predecessor"))!;
        using (var winnerScope = host.Services.CreateScope()) {
            var winner = winnerScope.ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>();
            Assert.True(await winner.RotateFamilyAsync((await winner.FindByReferenceIdAsync("predecessor"))!, [new() {
                Name = "winner", ReferenceId = "winner", Family = "rotation", Status = Statuses.Valid,
            }]));
        }
        Assert.False(await store.RotateFamilyAsync(stale, [new() {
            Name = "loser", ReferenceId = "loser", Family = "rotation", Status = Statuses.Valid,
        }]));
        Assert.False(await store.IsFamilyActiveAsync("rotation"));
        var winnerRow = await store.FindByReferenceIdAsync("winner");
        Assert.NotNull(winnerRow);
        Assert.Equal("winner", winnerRow.Name);
        Assert.Equal(Statuses.Revoked, winnerRow.Status);
        Assert.Null(await store.FindByReferenceIdAsync("loser"));
        await store.CreateAsync(new() { Name = "independent", ReferenceId = "independent", Status = Statuses.Valid });
        Assert.True(await store.TryRedeemAsync((await store.FindByReferenceIdAsync("independent"))!));
        Assert.Equal(Statuses.Redeemed, (await store.FindByReferenceIdAsync("independent"))!.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Security_Publication_Rollback_Then_Create_Update_Delete_Uses_One_Store(bool linq) {
        await using var host = await RepositoryTokenStoreIntegrationShould.VetoHost.CreateAsync(linq);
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
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Participant_Write_Veto_Rolls_Back_The_Credential_Publication(bool linq, bool revalidate) {
        var veto = new ParticipantVeto();
        await using var host = await RepositoryTokenStoreIntegrationShould.VetoHost.CreateAsync(linq, services => {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IRepositoryAddAdvisor<SchemataToken>>(veto));
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IRepositoryUpdateAdvisor<SchemataToken>>(veto));
        });
        if (revalidate) {
            using var seed = host.Services.CreateScope();
            var repository = seed.ServiceProvider.GetRequiredService<IRepository<SchemataToken>>();
            await repository.AddAsync(new() {
                Name = "retired", Parent = "users/veto", Provider = TokenTypes.SessionParticipant,
                Key = "sid-1\u001eapplications/client", SessionId = "sid-1", Application = "applications/client",
                Type = TokenTypes.SessionParticipant, Status = Statuses.Revoked,
            });
            await repository.CommitAsync();
        }
        veto.Enabled = true;
        using var scope = host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>();
        await Assert.ThrowsAsync<FailedPreconditionException>(() => store.CreateAsync(new() {
            Name = "rejected", ReferenceId = "rejected", Status = Statuses.Valid,
        }, beforeCommit: (transaction, ct) => store.EnlistParticipantAsync(
            transaction, "users/veto", "sid-1", "applications/client", ct)));

        using var verify = host.Services.CreateScope();
        var persisted = verify.ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>();
        Assert.Null(await persisted.FindByReferenceIdAsync("rejected"));
        Assert.Empty(await persisted.ListParticipantsAsync("users/veto", "sid-1"));
        if (revalidate) {
            Assert.Equal(Statuses.Revoked, (await persisted.GetAsync(
                "users/veto", TokenTypes.SessionParticipant, "sid-1\u001eapplications/client"))!.Status);
        }
    }

    private sealed class ParticipantVeto : IRepositoryAddAdvisor<SchemataToken>, IRepositoryUpdateAdvisor<SchemataToken>
    {
        public bool Enabled { get; set; }
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(
            AdviceContext context, IRepository<SchemataToken> repository, SchemataToken entity, MutationOptions options, CancellationToken ct) {
            return Task.FromResult(Enabled && entity.Type == TokenTypes.SessionParticipant
                ? AdviseResult.Block : AdviseResult.Continue);
        }
    }
}
