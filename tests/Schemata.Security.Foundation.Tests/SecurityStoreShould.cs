using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Security.Foundation.Stores;
using Schemata.Security.Skeleton.Entities;
using Xunit;
using static Schemata.Security.Skeleton.SecurityConstants;

namespace Schemata.Security.Foundation.Tests;

public class SecurityStoreShould
{
    [Fact]
    public async Task Find_By_A_Blank_Canonical_Name_Returns_Null() {
        var (store, _, _) = NewStore();

        Assert.Null(await store.FindByCanonicalNameAsync(null));
        Assert.Null(await store.FindByCanonicalNameAsync("  "));
    }

    [Fact]
    public async Task Find_By_Canonical_Name_Matches_Only_The_Row_Carrying_It() {
        var match = new SchemataSecurity { CanonicalName = "securities/s-1" };
        var other = new SchemataSecurity { CanonicalName = "securities/s-2" };
        var (store, _, _) = NewStore(r => {
            Func<Func<IQueryable<SchemataSecurity>, IQueryable<SchemataSecurity>>,
                 CancellationToken,
                 QueryOptions,
                 ValueTask<SchemataSecurity?>> replay =
                (predicate, _, _) => new(
                    predicate(new[] { match, other }.AsQueryable()).SingleOrDefault());

            r.Setup(x => x.SingleOrDefaultAsync(
                        It.IsAny<Func<IQueryable<SchemataSecurity>, IQueryable<SchemataSecurity>>>(),
                        It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
             .Returns(replay);
        });

        Assert.Same(match, await store.FindByCanonicalNameAsync("securities/s-1"));
    }

    [Fact]
    public async Task List_By_Parent_Filters_Kind_Usage_And_Status_Through_The_Predicate() {
        var rows = new[] {
            new SchemataSecurity {
                Parent = "applications/a-1", Kind = Kinds.Secret, Usage = Usages.Signing, Status = Statuses.Valid,
            },
            new SchemataSecurity {
                Parent = "applications/a-1", Kind = Kinds.Password, Usage = Usages.Authentication, Status = Statuses.Valid,
            },
            new SchemataSecurity {
                Parent = "applications/a-1", Kind = Kinds.Password, Usage = Usages.Signing, Status = Statuses.Valid,
            },
            new SchemataSecurity {
                Parent = "applications/a-1", Kind = Kinds.Secret, Usage = Usages.Authentication, Status = Statuses.Valid,
            },
            new SchemataSecurity {
                Parent = "applications/a-1", Kind = Kinds.Secret, Usage = Usages.Signing, Status = Statuses.Retired,
            },
            new SchemataSecurity {
                Parent = "applications/a-2", Kind = Kinds.Secret, Usage = Usages.Signing, Status = Statuses.Valid,
            },
        };
        var (store, _, _) = NewStore(r => SetupList(r, rows));

        var found = new List<SchemataSecurity>();
        await foreach (var security in store.ListByParentAsync(
                           "applications/a-1", Kinds.Secret, Usages.Signing, Statuses.Valid)) {
            found.Add(security);
        }

        Assert.Same(rows[0], Assert.Single(found));
    }

    [Fact]
    public async Task List_By_Parent_Orders_By_Create_Time_Descending_Then_Key() {
        var rows = new[] {
            new SchemataSecurity {
                Parent = "applications/a-1", Name = "a", Key = "c", CreateTime = new DateTime(2026, 1, 1),
            },
            new SchemataSecurity {
                Parent = "applications/a-1", Name = "c", Key = "a", CreateTime = new DateTime(2026, 3, 1),
            },
            new SchemataSecurity {
                Parent = "applications/a-1", Name = "b", Key = "b", CreateTime = new DateTime(2026, 3, 1),
            },
        };
        var (store, _, _) = NewStore(r => SetupList(r, rows));

        var found = new List<SchemataSecurity>();
        await foreach (var security in store.ListByParentAsync("applications/a-1")) {
            found.Add(security);
        }

        Assert.Equal(new[] { 1, 2, 0 }, found.Select(row => Array.IndexOf(rows, row)));
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("delete")]
    [InlineData("enlisted-create")]
    [InlineData("standalone-create")]
    [InlineData("standalone-update")]
    public async Task Reject_A_Primary_Mutation_Without_Committing_Or_Running_A_Participant(string operation) {
        var row = new SchemataSecurity { Name = "secret", CanonicalName = "securities/secret" };
        var work = new Mock<IUnitOfWork>();
        var (store, _, mutation) = NewStore(repository =>
            repository.Setup(r => r.Begin(null)).Returns(work.Object));
        mutation.Setup(m => m.CreateAsync(row, work.Object, CancellationToken.None)).ReturnsAsync(MutationResult.NoWrite);
        mutation.Setup(m => m.UpdateAsync(row, work.Object, Operations.Update, CancellationToken.None)).ReturnsAsync(MutationResult.NoWrite);
        mutation.Setup(m => m.DeleteAsync(row, null, Operations.Delete, CancellationToken.None)).ReturnsAsync(MutationResult.NoWrite);
        mutation.Setup(m => m.CreateAsync(row, null, CancellationToken.None)).ReturnsAsync(MutationResult.NoWrite);
        mutation.Setup(m => m.UpdateAsync(row, null, Operations.Update, CancellationToken.None)).ReturnsAsync(MutationResult.NoWrite);

        var participated = false;
        Task Participate(IUnitOfWork _, CancellationToken __) {
            participated = true;
            return Task.CompletedTask;
        }

        await Assert.ThrowsAsync<FailedPreconditionException>(() => operation switch {
            "create" => store.CreateAsync(row, beforeCommit: Participate),
            "update" => store.UpdateAsync(row, beforeCommit: Participate),
            "delete" => store.DeleteAsync(row),
            "enlisted-create" => store.CreateAsync(row, work.Object),
            "standalone-create" => store.CreateAsync(row),
            _ => store.UpdateAsync(row),
        });
        Assert.False(participated);
        work.Verify(w => w.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    private static (
        SecurityStore<SchemataSecurity>           Store,
        Mock<IRepository<SchemataSecurity>>       Repository,
        Mock<IResourceMutation<SchemataSecurity>> Mutation
    ) NewStore(Action<Mock<IRepository<SchemataSecurity>>>? configure = null) {
        var repository = new Mock<IRepository<SchemataSecurity>>();
        configure?.Invoke(repository);

        var mutation = new Mock<IResourceMutation<SchemataSecurity>>();
        var provider = new Mock<IServiceProvider>();
        provider.Setup(p => p.GetService(typeof(IRepository<SchemataSecurity>))).Returns(repository.Object);

        return (new(mutation.Object, provider.Object), repository, mutation);
    }

    private static void SetupList(Mock<IRepository<SchemataSecurity>> repository, SchemataSecurity[] rows) {
        repository.Setup(r => r.ListAsync(
                       It.IsAny<Func<IQueryable<SchemataSecurity>, IQueryable<SchemataSecurity>>>(),
                       It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<SchemataSecurity>, IQueryable<SchemataSecurity>> predicate,
                            CancellationToken _, QueryOptions _) => EnumerateAsync(predicate(rows.AsQueryable())));
    }

    private static async IAsyncEnumerable<T> EnumerateAsync<T>(IEnumerable<T> items) {
        foreach (var item in items) {
            yield return item;
        }

        await Task.CompletedTask;
    }
}
