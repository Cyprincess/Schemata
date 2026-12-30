using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository.Advisors;
using Xunit;

namespace Schemata.Entity.Repository.Integration.Tests;

public sealed class RepositoryCommitShould
{
    [Fact]
    public async Task Unenlisted_Query_Does_Not_Suppress_Eviction_For_A_Later_Write() {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var commits = new CommitRecorder();
        await using var services = await CreateHostAsync(connection, commits);
        await using var scope = services.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<Entry>>();

        await repository.CountAsync<Entry>(q => q, default, new QueryOptions(IgnoreCacheEviction: true));
        Assert.Equal(MutationResult.Applied, await repository.UpdateAsync(new Entry { Id = 1, Value = "changed" }));
        await repository.CommitAsync();

        Assert.Equal([false], commits.IgnoreEviction);
        Assert.Equal("changed", await ReadValueAsync(services));
    }

    [Fact]
    public async Task Suppressing_Eviction_For_A_Write_Does_Not_Suppress_The_Next_Commit() {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var commits = new CommitRecorder();
        await using var services = await CreateHostAsync(connection, commits);
        await using var scope = services.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<Entry>>();

        Assert.Equal(MutationResult.Applied, await repository.UpdateAsync(new Entry { Id = 1, Value = "first" },
            default, new MutationOptions(IgnoreCacheEviction: true)));
        await repository.CommitAsync();
        Assert.Equal([true], commits.IgnoreEviction);
        Assert.Equal("first", await ReadValueAsync(services));

        Assert.Equal(MutationResult.Applied, await repository.UpdateAsync(new Entry { Id = 1, Value = "second" }));
        await repository.CommitAsync();
        Assert.Equal([true, false], commits.IgnoreEviction);
        Assert.Equal("second", await ReadValueAsync(services));
    }

    private static async Task<ServiceProvider> CreateHostAsync(SqliteConnection connection, CommitRecorder commits) {
        var services = new ServiceCollection();
        services.AddDbContextFactory<CommitContext>(options => options.UseSqlite(connection));
        services.AddRepository<Entry, EfCoreRepository<CommitContext, Entry>>();
        services.AddSingleton<IRepositoryCommittedAdvisor<Entry>>(commits);
        var root = services.BuildServiceProvider();
        try {
            await using var db = await root.GetRequiredService<IDbContextFactory<CommitContext>>().CreateDbContextAsync();
            await db.Database.EnsureCreatedAsync();
            db.Add(new Entry { Id = 1, Value = "initial" });
            await db.SaveChangesAsync();
            return root;
        } catch {
            await root.DisposeAsync();
            throw;
        }
    }

    private static async Task<string> ReadValueAsync(IServiceProvider services) {
        await using var db = await services.GetRequiredService<IDbContextFactory<CommitContext>>().CreateDbContextAsync();
        return (await db.Set<Entry>().SingleAsync()).Value;
    }

    private sealed class CommitRecorder : IRepositoryCommittedAdvisor<Entry>
    {
        public List<bool> IgnoreEviction { get; } = [];

        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, IRepository<Entry> repository, MutationOptions options,
            CancellationToken ct) {
            IgnoreEviction.Add(options.IgnoreCacheEviction);
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class CommitContext(DbContextOptions<CommitContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Entry>();
    }

    private sealed class Entry
    {
        public int Id { get; set; }
        public string Value { get; set; } = string.Empty;
    }
}
