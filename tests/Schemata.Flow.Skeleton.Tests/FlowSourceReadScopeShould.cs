using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Entities;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;

namespace Schemata.Flow.Skeleton.Tests;

public class FlowSourceReadScopeShould
{
    [Fact]
    public async Task SourceRead_PassesOwnerAndSoftDeleteOverrides() {
        QueryOptions? observed = null;
        var context = Context(Execution(SourceRepository(options => observed = options)));
        await context.SourceAsync<Source>("source");

        Assert.True(observed is { IgnoreOwner: true, IgnoreSoftDelete: true });
    }

    [Fact]
    public async Task Parallel_SourceReads_On_Distinct_Repositories_Keep_Their_Own_Options() {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var left = new Source { CanonicalName = "sources/left" };
        var right = new Source { CanonicalName = "sources/right" };

        async ValueTask<Source?> ReadAsync(Source result) {
            if (Interlocked.Increment(ref entered) == 2) release.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return result;
        }

        Mock<IRepository<Source>> Repository(Source result) {
            var repository = new Mock<IRepository<Source>>(MockBehavior.Strict);
            repository.Setup(value => value.Join(It.IsAny<IUnitOfWork>()));
            repository.Setup(value => value.SingleOrDefaultAsync(
                It.Is<Func<IQueryable<Source>, IQueryable<Source>>>(query => query(new[] { result }.AsQueryable()).Single() == result),
                CancellationToken.None, It.Is<QueryOptions>(options => options.IgnoreOwner && options.IgnoreSoftDelete)))
                      .Returns(() => ReadAsync(result));
            return repository;
        }

        var values = await Task.WhenAll(
            Context(Execution(Repository(left), "sources/left")).SourceAsync<Source>("source").AsTask(),
            Context(Execution(Repository(right), "sources/right")).SourceAsync<Source>("source").AsTask());

        Assert.Equal(["sources/left", "sources/right"], values.Select(value => value.CanonicalName));
    }

    private static Mock<IRepository<Source>> SourceRepository(Action<QueryOptions> observe) {
        var repository = new Mock<IRepository<Source>>();
        repository.Setup(r => r.Join(It.IsAny<IUnitOfWork>()));
        repository.Setup(r => r.SingleOrDefaultAsync(
                      It.IsAny<Func<IQueryable<Source>, IQueryable<Source>>>(),
                      It.IsAny<CancellationToken>(),
                      It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<Source>, IQueryable<Source>> _, CancellationToken _, QueryOptions options) => {
                      observe(options);
                      return new ValueTask<Source?>(new Source { CanonicalName = "sources/one" });
                  });
        return repository;
    }

    private static FlowExecutionContext Execution(Mock<IRepository<Source>> sources, string canonicalName = "sources/one") {
        var services = new ServiceCollection()
                      .AddSingleton(sources.Object)
                      .AddSingleton(new Mock<IRepository<SchemataProcessSource>>().Object)
                      .BuildServiceProvider();
        return new(Mock.Of<IUnitOfWork>(), services) {
            CreateProcessAsync  = (_, _) => Task.CompletedTask,
            CreateTokenAsync    = (_, _) => Task.CompletedTask,
            PersistSnapshotAsync = (_, _) => Task.CompletedTask,
            FindSourceBinding   = (_, _, _) => new SchemataProcessSource {
                Name       = "source",
                Source     = canonicalName,
                SourceType = typeof(Source).FullName!,
            },
        };
    }

    private static FlowTaskContext Context(FlowExecutionContext execution) {
        return new(new(),
                   new SchemataProcess { CanonicalName = "processes/one" },
                   new SchemataProcessToken { CanonicalName = "tokens/one" },
                   execution);
    }

    [CanonicalName("sources/{source}")]
    public sealed class Source : ICanonicalName
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }
}
