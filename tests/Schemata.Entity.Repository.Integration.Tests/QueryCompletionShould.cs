using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository.Advisors;
using Xunit;

namespace Schemata.Entity.Repository.Integration.Tests;

public sealed class QueryCompletionShould
{
    [Fact]
    public async Task Count_Returns_The_Advised_Result_And_Completes_Both_Stages_In_Order() {
        var completion = new List<(string Stage, int Result)>();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var host = await CreateHostAsync(connection, new QueryAdvice(ctx => completion.Add(("query", ctx.Result))),
            new ResultAdvice(ctx => completion.Add(("result", ctx.Result))));
        await using var scope = host.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<Entry>>();

        Assert.Equal(6, await repository.CountAsync<Entry>(query => query.Where(row => row.Id < 4)));
        Assert.Equal([("query", 6), ("result", 6)], completion);
    }

    [Fact]
    public async Task Count_Releases_Advisor_State_And_Preserves_The_Query_Cancellation() {
        using var source = new CancellationTokenSource();
        var completions = 0;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var host = await CreateHostAsync(connection, new QueryAdvice(_ => completions++),
            interceptor: new CancelQuery(source));
        await using var scope = host.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<Entry>>();

        var transformed = false;
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repository.CountAsync<Entry>(query => {
            transformed = true;
            return query.Where(row => row.Id < 4);
        }, source.Token).AsTask());

        Assert.True(transformed);
        Assert.Equal(source.Token, error.CancellationToken);
        Assert.Equal(1, completions);
    }

    private static async Task<ServiceProvider> CreateHostAsync(SqliteConnection connection, QueryAdvice query,
        ResultAdvice? result = null, DbCommandInterceptor? interceptor = null) {
        var services = new ServiceCollection();
        services.AddDbContextFactory<QueryDb>(options => {
            options.UseSqlite(connection);
            if (interceptor is not null) {
                options.AddInterceptors(interceptor);
            }
        });
        services.AddRepository<Entry, EfCoreRepository<QueryDb, Entry>>();
        services.AddSingleton<IRepositoryQueryAdvisor<Entry, Entry, int>>(query);
        if (result is not null) {
            services.AddSingleton<IRepositoryResultAdvisor<Entry, Entry, int>>(result);
        }
        var host = services.BuildServiceProvider();
        try {
            await using var db = await host.GetRequiredService<IDbContextFactory<QueryDb>>().CreateDbContextAsync();
            await db.Database.EnsureCreatedAsync();
            db.AddRange(new Entry { Id = 1 }, new Entry { Id = 2 }, new Entry { Id = 3 }, new Entry { Id = 4 });
            await db.SaveChangesAsync();
            return host;
        } catch {
            await host.DisposeAsync();
            throw;
        }
    }

    private sealed class QueryAdvice(Action<QueryContext<Entry, Entry, int>> complete) : IRepositoryQueryAdvisor<Entry, Entry, int>
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, QueryContext<Entry, Entry, int> query, CancellationToken ct) {
            query.OnCompleted(complete);
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class ResultAdvice(Action<QueryContext<Entry, Entry, int>> complete) : IRepositoryResultAdvisor<Entry, Entry, int>
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, QueryContext<Entry, Entry, int> query, CancellationToken ct) {
            query.Result *= 2;
            query.OnCompleted(complete);
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class CancelQuery(CancellationTokenSource source) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken ct = default) {
            if (eventData.CommandSource == CommandSource.LinqQuery) {
                source.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class QueryDb(DbContextOptions<QueryDb> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Entry>();
    }

    private sealed class Entry
    {
        public int Id { get; set; }
    }
}
