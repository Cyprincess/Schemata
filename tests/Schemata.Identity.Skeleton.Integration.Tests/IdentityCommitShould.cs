using System;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Common.Errors;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Integration.Tests.Fixtures;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Identity.Skeleton.Stores;
using Xunit;

namespace Schemata.Identity.Skeleton.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class IdentityCommitShould
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Manager_Only_Translates_A_Conflict_When_It_Owns_The_Write(bool linq, bool role, bool external) {
        await using var database = new IdentityDatabase(linq, configure: services =>
            services.AddScoped<IdentityErrorDescriber, TestErrors>());
        await database.SeedAsync();
        if (role) {
            await CompareAsync<SchemataRole>(database, "roles/owner", linq, external,
                (services, entity, unit) => services.GetRequiredService<SchemataRoleManager<SchemataRole>>().UpdateAsync(entity, unit),
                services => ((IRoleProvisioningStore<SchemataRole>)services.GetRequiredService<IRoleStore<SchemataRole>>()).BeginProvisioning());
        } else {
            await CompareAsync<SchemataUser>(database, "users/owner", linq, external,
                (services, entity, unit) => services.GetRequiredService<SchemataUserManager<SchemataUser>>().UpdateAsync(entity, unit),
                services => ((IUserProvisioningStore<SchemataUser>)services.GetRequiredService<IUserStore<SchemataUser>>()).BeginProvisioning());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Membership_And_User_Write_Roll_Back_Together_When_The_User_Is_Stale(bool linq) {
        await using var database = new IdentityDatabase(linq);
        await database.SeedAsync();
        var stale = await database.ReadAsync<SchemataUser>("users/owner");
        var winner = await database.ReadAsync<SchemataUser>("users/owner");
        winner.DisplayName = "Winner";
        await using (var scope = database.Services.CreateAsyncScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            Assert.True((await manager.UpdateAsync(winner)).Succeeded);
        }

        await using (var scope = database.Services.CreateAsyncScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            var result = await manager.AddToRoleAsync(stale, "other");
            Assert.False(result.Succeeded);
            Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), Assert.Single(result.Errors).Code);
        }

        Assert.Equal("Winner", (await database.ReadAsync<SchemataUser>("users/owner")).DisplayName);
        await using var verification = database.Services.CreateAsyncScope();
        var links = verification.ServiceProvider.GetRequiredService<IRepository<SchemataUserRole>>();
        Assert.Empty(await links.ListAsync(query => query.Where(link =>
            link.UserId == "users/owner" && link.RoleId == "roles/other")).ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Post_Commit_Abort_Propagates_And_Leaves_The_Write_Committed(bool linq) {
        var failure = SchemataResourceErrors.ConditionalWriteConflict(typeof(SchemataUser), "users/owner");
        await using var database = new IdentityDatabase(linq, configure: services =>
            services.AddSingleton<IResourceMutationCommittedAdvisor<SchemataUser>>(new ThrowAfterCommit(failure)));
        await database.SeedAsync();
        var user = await database.ReadAsync<SchemataUser>("users/owner");
        user.DisplayName = "Committed";
        await using (var scope = database.Services.CreateAsyncScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            Assert.Same(failure, await Assert.ThrowsAsync<AbortedException>(() => manager.UpdateAsync(user, null)));
        }

        Assert.Equal("Committed", (await database.ReadAsync<SchemataUser>("users/owner")).DisplayName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Failed_Commit_Acknowledgement_And_Cancellation_Are_Not_Identity_Conflicts(bool cancel) {
        using var cancellation = new CancellationTokenSource();
        var acknowledgement = new CommitAcknowledgement(cancellation, cancel);
        await using var database = new IdentityDatabase(false, interceptor: acknowledgement);
        await database.SeedAsync();
        var role = await database.ReadAsync<SchemataRole>("roles/owner");
        role.DisplayName = "Saved without acknowledgement";
        acknowledgement.Armed = true;
        await using (var scope = database.Services.CreateAsyncScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<SchemataRoleManager<SchemataRole>>();
            var thrown = await Record.ExceptionAsync(() => manager.UpdateAsync(role, null, cancellation.Token));
            var cause = thrown is AggregateException aggregate ? aggregate.InnerExceptions[0] : thrown;
            if (cancel) {
                Assert.Equal(cancellation.Token, Assert.IsType<OperationCanceledException>(cause).CancellationToken);
            } else {
                Assert.IsType<AbortedException>(cause);
            }
        }

        Assert.Equal("Saved without acknowledgement", (await database.ReadAsync<SchemataRole>("roles/owner")).DisplayName);
    }

    [Fact]
    public async Task Recovery_Redemption_Propagates_A_Failed_Save_Acknowledgement_Even_When_The_Code_Was_Consumed() {
        var acknowledgement = new SaveAcknowledgement();
        await using var database = new IdentityDatabase(false, interceptor: acknowledgement);
        await database.SeedAsync();
        var user = await database.ReadAsync<SchemataUser>("users/owner");
        await using (var scope = database.Services.CreateAsyncScope()) {
            var store = (IUserTwoFactorRecoveryCodeStore<SchemataUser>)scope.ServiceProvider.GetRequiredService<IUserStore<SchemataUser>>();
            await store.ReplaceCodesAsync(user, ["alpha", "bravo"], CancellationToken.None);
        }

        acknowledgement.Armed = true;
        await using (var scope = database.Services.CreateAsyncScope()) {
            var store = (IUserTwoFactorRecoveryCodeStore<SchemataUser>)scope.ServiceProvider.GetRequiredService<IUserStore<SchemataUser>>();
            await Assert.ThrowsAsync<AbortedException>(() => store.RedeemCodeAsync(user, "alpha", CancellationToken.None));
        }

        await using var verification = database.Services.CreateAsyncScope();
        var reloaded = (IUserTwoFactorRecoveryCodeStore<SchemataUser>)verification.ServiceProvider.GetRequiredService<IUserStore<SchemataUser>>();
        Assert.Equal(1, await reloaded.CountCodesAsync(user, CancellationToken.None));
        Assert.False(await reloaded.RedeemCodeAsync(user, "alpha", CancellationToken.None));
    }

    private static async Task CompareAsync<TEntity>(IdentityDatabase database, string name, bool linq, bool external,
        Func<IServiceProvider, TEntity, IUnitOfWork?, Task<IdentityResult>> update,
        Func<IServiceProvider, IUnitOfWork> begin)
        where TEntity : class, ICanonicalName, IDescriptive {
        var stale = await database.ReadAsync<TEntity>(name);
        var winner = await database.ReadAsync<TEntity>(name);
        winner.DisplayName = "Winner";
        await using (var scope = database.Services.CreateAsyncScope()) {
            Assert.True((await update(scope.ServiceProvider, winner, null)).Succeeded);
        }

        stale.DisplayName = "Stale";
        await using (var scope = database.Services.CreateAsyncScope()) {
            var services = scope.ServiceProvider;
            if (!external) {
                var result = await update(services, stale, null);
                Assert.False(result.Succeeded);
                var error = Assert.Single(result.Errors);
                Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), error.Code);
                Assert.Equal(TestErrors.ConflictDescription, error.Description);
            } else {
                await using var outer = begin(services);
                if (linq) {
                    await Assert.ThrowsAsync<AbortedException>(() => update(services, stale, outer));
                } else {
                    Assert.True((await update(services, stale, outer)).Succeeded);
                    await Assert.ThrowsAsync<AbortedException>(() => outer.CommitAsync());
                }
            }
        }

        Assert.Equal("Winner", (await database.ReadAsync<TEntity>(name)).DisplayName);
    }

    private sealed class TestErrors : IdentityErrorDescriber
    {
        public const string ConflictDescription = "Identity host concurrency error";
        public override IdentityError ConcurrencyFailure() => new() {
            Code = nameof(ConcurrencyFailure),
            Description = ConflictDescription,
        };
    }

    private sealed class ThrowAfterCommit(AbortedException failure) : IResourceMutationCommittedAdvisor<SchemataUser>
    {
        public int Order => 0;
        public Func<CancellationToken, Task>? Prepare(SchemataUser entity, Operations operation) =>
            operation == Operations.Update ? _ => Task.FromException(failure) : null;
    }

    private sealed class SaveAcknowledgement : SaveChangesInterceptor
    {
        public bool Armed { get; set; }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default) {
            return Armed
                ? ValueTask.FromException<int>(new DbUpdateConcurrencyException("Acknowledgement failed after save."))
                : ValueTask.FromResult(result);
        }
    }

    private sealed class CommitAcknowledgement(CancellationTokenSource cancellation, bool cancel) : DbTransactionInterceptor
    {
        public bool Armed { get; set; }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default) {
            if (!Armed) return Task.CompletedTask;
            if (!cancel) return Task.FromException(new DbUpdateConcurrencyException("Acknowledgement failed after commit."));
            cancellation.Cancel();
            return Task.FromException(new OperationCanceledException(cancellationToken));
        }
    }
}
