using System;
using System.Linq;
using System.Threading.Tasks;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.LinqToDB.Integration.Tests.Fixtures;
using Xunit;
using static Schemata.Tests.Shared.LinqToDbCommitFaultFixture;

namespace Schemata.Entity.LinqToDB.Integration.Tests;

[Trait("Category", "Integration")]
public class CommitFailureShould : IAsyncLifetime
{
    private readonly IntegrationFixture _fixture = new();

    #region IAsyncLifetime Members

    public Task InitializeAsync() { return _fixture.InitializeAsync(); }

    public Task DisposeAsync() { return _fixture.DisposeAsync(); }

    #endregion

    [Fact]
    public async Task FailedInsert_RollsBackTransaction() {
        var existing = await SeedAsync("existing");

        {
            var (repository, scope) = _fixture.CreateScopeWithRepository();
            using (scope) {
                // LinqToDB executes inserts immediately, so the provider rejects the duplicate during AddAsync.
                await Assert.ThrowsAsync<AlreadyExistsException>(() => repository.AddAsync(new() {
                    Uid      = existing,
                    FullName = "duplicate",
                    Name     = "duplicate",
                    Age      = 1,
                    Grade    = 1,
                }));

                // Scope disposal rolls back the implicit unit of work's transaction.
            }
        }

        {
            var (verifier, verifyScope) = _fixture.CreateScopeWithRepository();
            using (verifyScope) {
                var duplicates = await verifier.CountAsync<Student>(q => q.Where(s => s.Uid == existing));
                Assert.Equal(1, duplicates);
                var retained = await verifier.FirstOrDefaultAsync<Student>(q => q.Where(s => s.Uid == existing));
                Assert.Equal("existing", retained?.FullName);
            }
        }
    }

    [Fact]
    public async Task LostAcknowledgement_PreservesOriginalFailure_AndSkipsRollbackSinks() {
        using var fixture = new FaultFixture(new() {
            FailCommitAfterSave = true,
            FailRollback        = true,
            FailDispose         = true,
        });
        var rolledBack = 0;

        var (repository, unit, scope) = fixture.CreateScope();
        using (scope) {
            repository.Join(unit);
            unit.AddRollbackSink(() => rolledBack++);
            await repository.AddAsync(new FaultRow {
                Uid      = Guid.NewGuid(),
                FullName = "Durable Row",
                Name     = "durable",
                Age      = 20,
                Grade    = 1,
            });

            var error = await Assert.ThrowsAsync<AggregateException>(() => unit.CommitAsync());

            Assert.IsType<LostAcknowledgementException>(error.InnerExceptions[0]);
            Assert.Equal(["rollback failed", "dispose failed"], error.InnerExceptions.Skip(1).Select(e => e.Message));
        }

        Assert.Equal(0, rolledBack);
        Assert.Equal(["commit", "rollback", "dispose"], fixture.Settings.Events);
        Assert.Equal(1, await fixture.FreshCountAsync("durable"));
    }

    [Fact]
    public async Task ExplicitRollback_RunsRollbackSinkAfterConfirmedRollback() {
        using var fixture = new FaultFixture(new());

        var (repository, unit, scope) = fixture.CreateScope();
        using (scope) {
            repository.Join(unit);
            unit.AddRollbackSink(() => fixture.Settings.Events.Add("rollback-sink"));
            await repository.AddAsync(new FaultRow {
                Uid      = Guid.NewGuid(),
                FullName = "Rollback Row",
                Name     = "rollback",
                Age      = 20,
                Grade    = 1,
            });

            await unit.RollbackAsync();
        }

        Assert.Equal(["rollback", "rollback-sink", "dispose"], fixture.Settings.Events);
        Assert.Equal(0, await fixture.FreshCountAsync("rollback"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Confirmed_Rollback_Runs_All_Sinks_Before_Cleanup(int completion) {
        using var fixture = new FaultFixture(new() { FailDispose = true });
        var (repository, unit, scope) = fixture.CreateScope();
        using (scope) {
            repository.Join(unit);
            unit.AddRollbackSink(() => throw new InvalidOperationException("first reset"));
            unit.AddRollbackSink(() => fixture.Settings.Events.Add("rollback-sink"));
            unit.AddRollbackSink(() => throw new InvalidOperationException("last reset"));
            await repository.AddAsync(new FaultRow { Name = "pending-resets", FullName = "Pending resets" });

            var error = completion switch {
                0 => await Assert.ThrowsAsync<AggregateException>(() => unit.RollbackAsync()),
                1 => await Assert.ThrowsAsync<AggregateException>(() => unit.DisposeAsync().AsTask()),
                _ => Assert.Throws<AggregateException>(() => unit.Dispose()),
            };

            Assert.Equal(["first reset", "last reset", "dispose failed"], error.InnerExceptions.Select(e => e.Message));
        }

        Assert.Equal(["rollback", "rollback-sink", "dispose"], fixture.Settings.Events);
        Assert.Equal(0, await fixture.FreshCountAsync("pending-resets"));
    }

    [Fact]
    public async Task PostCommitDisposalFailure_DoesNotRunRollbackSinks() {
        using var fixture = new FaultFixture(new() { FailDispose = true });
        var rolledBack = 0;
        var committed  = 0;

        var (repository, unit, scope) = fixture.CreateScope();
        using (scope) {
            repository.Join(unit);
            unit.AddRollbackSink(() => rolledBack++);
            unit.AddCommitSink(0, _ => {
                committed++;
                return Task.CompletedTask;
            });
            await repository.AddAsync(new FaultRow {
                Uid      = Guid.NewGuid(),
                FullName = "Committed Row",
                Name     = "committed",
                Age      = 20,
                Grade    = 1,
            });

            var error = await Assert.ThrowsAsync<CleanupException>(() => unit.CommitAsync());
            Assert.Equal("dispose failed", error.Message);
        }

        Assert.Equal(0, rolledBack);
        Assert.Equal(1, committed);
        Assert.Equal(1, await fixture.FreshCountAsync("committed"));
    }

    [Fact]
    public async Task CommitSinkFailure_PrecedesDisposalFailure() {
        using var fixture = new FaultFixture(new() { FailDispose = true });
        var rolledBack = 0;

        var (repository, unit, scope) = fixture.CreateScope();
        using (scope) {
            repository.Join(unit);
            unit.AddRollbackSink(() => rolledBack++);
            unit.AddCommitSink(0, _ => {
                fixture.Settings.Events.Add("commit-sink");
                throw new CleanupException("commit-sink failed");
            });
            unit.AddCommitSink(1, _ => {
                fixture.Settings.Events.Add("later-commit-sink");
                return Task.CompletedTask;
            });
            await repository.AddAsync(new FaultRow {
                Uid      = Guid.NewGuid(),
                FullName = "Sink Row",
                Name     = "sink",
                Age      = 20,
                Grade    = 1,
            });

            var error = await Assert.ThrowsAsync<AggregateException>(() => unit.CommitAsync());

            Assert.Equal(["commit-sink failed", "dispose failed"], error.InnerExceptions.Select(e => e.Message));
        }

        Assert.Equal(0, rolledBack);
        Assert.Equal(["commit", "commit-sink", "later-commit-sink", "dispose"], fixture.Settings.Events);
        Assert.Equal(1, await fixture.FreshCountAsync("sink"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_Disposal_Rollback_Does_Not_Publish_Release_Evidence(bool asynchronous) {
        using var fixture = new FaultFixture(new() { FailRollback = true, FailDispose = true });
        var (repository, unit, scope) = fixture.CreateScope();
        using (scope) {
            repository.Join(unit);
            var released = false;
            unit.AddRollbackSink(() => released = true);
            await repository.AddAsync(new FaultRow { Uid = Guid.NewGuid(), FullName = "Pending", Name = "pending", Age = 20, Grade = 1 });

            var error = asynchronous
                ? await Assert.ThrowsAsync<AggregateException>(async () => await unit.DisposeAsync())
                : Assert.Throws<AggregateException>(() => unit.Dispose());

            Assert.Equal("rollback failed", error.InnerExceptions[0].Message);
            Assert.Equal("dispose failed", error.InnerExceptions[1].Message);
            Assert.False(released);
            Assert.Equal(new[] { "rollback", "dispose" }, fixture.Settings.Events.Take(2));
        }
    }

    private async Task<Guid> SeedAsync(string name) {
        var id = Guid.NewGuid();
        var (repository, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            await repository.AddAsync(new() {
                                          Uid      = id,
                                          FullName = name,
                                          Name     = name,
                                          Age      = 20,
                                          Grade    = 1,
                                      });
            await repository.CommitAsync();
        }

        return id;
    }

}
