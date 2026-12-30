using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Tests.Shared;
using Xunit;

namespace Schemata.Flow.Skeleton.Tests;

public class FlowTaskContextShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reject_Source_Type_Mismatch_Before_Resolving_Requested_Repository(bool matching) {
        var binding = new SchemataProcessSource {
            Name = "source", Source = "sources/one",
            SourceType = matching ? typeof(Source).FullName! : typeof(SchemataProcess).FullName!,
        };
        var bindings = new Mock<IRepository<SchemataProcessSource>>();
        var sources = new Mock<IRepository<Source>>(MockBehavior.Strict);
        var services = new ServiceCollection().AddSingleton(bindings.Object).AddSingleton(sources.Object).BuildServiceProvider();
        var uow = Mock.Of<IUnitOfWork>();
        var source = new Source { CanonicalName = "sources/one" };
        sources.Setup(r => r.Join(uow));
        sources.Setup(r => r.SingleOrDefaultAsync(
                   It.IsAny<Func<System.Linq.IQueryable<Source>, System.Linq.IQueryable<Source>>>(),
                   It.IsAny<CancellationToken>(),
                   It.IsAny<QueryOptions>())).ReturnsAsync(source);
        var execution = new FlowExecutionContext(uow, services) {
            CreateProcessAsync = (_, _) => throw new NotSupportedException(),
            CreateTokenAsync = (_, _) => throw new NotSupportedException(),
            PersistSnapshotAsync = (_, _) => throw new NotSupportedException(),
            FindSourceBinding = (_, _, _) => binding,
        };
        var context = new FlowTaskContext(new(),
            new SchemataProcess { CanonicalName = "processes/one" },
            new SchemataProcessToken { CanonicalName = "tokens/one" }, execution);

        if (matching) {
            Assert.Same(source, await context.SourceAsync<Source>("source"));
        } else {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await context.SourceAsync<Source>("source"));
            Assert.Contains(binding.SourceType, error.Message);
            sources.Verify(r => r.Join(It.IsAny<IUnitOfWork>()), Times.Never);
        }
    }

    [Fact]
    public async Task Require_The_Token_Owner_Before_Reading_An_Ancestor_Binding() {
        using var services = new ServiceCollection().BuildServiceProvider();
        var execution = new FlowExecutionContext(Mock.Of<IUnitOfWork>(), services) {
            CreateProcessAsync = (_, _) => throw new NotSupportedException(),
            CreateTokenAsync = (_, _) => throw new NotSupportedException(),
            PersistSnapshotAsync = (_, _) => throw new NotSupportedException(),
            FindPersistedSourceAsync = (_, _, _, _) => ValueTask.FromResult<SchemataProcessSource?>(null),
        };
        var context = new FlowTaskContext(new(), new() { CanonicalName = "processes/one" },
            new() { CanonicalName = "tokens/child", Spawner = "tokens/parent" }, execution);

        await Assert.ThrowsAsync<FailedPreconditionException>(async () => await context.SourceAsync<Source>("source"));
    }

    [Theory]
    [InlineData("processes/one", "sources/parent")]
    [InlineData("processes/other", "sources/process")]
    public async Task Inherit_Only_An_Ancestor_Binding_In_The_Same_Process(string owner, string expected) {
        var sources = new Mock<IRepository<Source>>();
        Source[] rows = [new() { CanonicalName = "sources/parent" }, new() { CanonicalName = "sources/process" }];
        sources.Setup(r => r.SingleOrDefaultAsync(
            It.IsAny<Func<IQueryable<Source>, IQueryable<Source>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .Returns((Func<IQueryable<Source>, IQueryable<Source>> query, CancellationToken _, QueryOptions _) =>
                ValueTask.FromResult(query(rows.AsQueryable()).SingleOrDefault()));
        using var services = new ServiceCollection().AddSingleton(sources.Object).BuildServiceProvider();
        var execution = new FlowExecutionContext(Mock.Of<IUnitOfWork>(), services) {
            CreateProcessAsync = (_, _) => throw new NotSupportedException(),
            CreateTokenAsync = (_, _) => throw new NotSupportedException(),
            PersistSnapshotAsync = (_, _) => throw new NotSupportedException(),
            FindTokenAsync = (process, token, _) => ValueTask.FromResult<SchemataProcessToken?>(
                process == "processes/one" && token == "tokens/parent" ? new() { CanonicalName = token, Process = owner } : null),
            FindPersistedSourceAsync = (_, token, name, _) => ValueTask.FromResult<SchemataProcessSource?>(
                token == "tokens/child" ? null : new() {
                    Name = name, SourceType = typeof(Source).FullName!,
                    Source = token is null ? "sources/process" : "sources/parent",
                }),
        };
        var context = new FlowTaskContext(new(), new() { CanonicalName = "processes/one" },
            new() { CanonicalName = "tokens/child", Spawner = "tokens/parent" }, execution);

        Assert.Equal(expected, (await context.SourceAsync<Source>("source")).CanonicalName);
    }

    [Fact]
    public void Get_Required_Service_Joins_Repository_To_Unit_Of_Work() {
        var uow        = Mock.Of<IUnitOfWork>();
        var repository = new Mock<IRepository<SchemataProcessSource>>();
        var context    = Context(uow, new ServiceCollection().AddSingleton(repository.Object).BuildServiceProvider());

        var resolved = context.GetRequiredService<IRepository<SchemataProcessSource>>();

        Assert.Same(repository.Object, resolved);
        repository.Verify(r => r.Join(uow), Times.Once);
    }

    [Fact]
    public void Get_Service_Returns_Null_For_Unregistered_Service() {
        var context = Context(Mock.Of<IUnitOfWork>(), new ServiceCollection().BuildServiceProvider());

        Assert.Null(context.GetService<IRepository<SchemataProcessSource>>());
    }

    [Fact]
    public void Get_Required_Service_Resolves_Keyed_Registration() {
        var work = Mock.Of<IUnitOfWork>();
        var primary = new Mock<IRepository<Source>>(MockBehavior.Strict);
        var fallback = new Mock<IRepository<Source>>(MockBehavior.Strict);
        fallback.Setup(value => value.Join(work));
        var widget = new Widget("fallback");
        var services = new Mock<IKeyedServiceProvider>();
        services.Setup(value => value.GetRequiredKeyedService(typeof(IRepository<Source>), "primary")).Returns(primary.Object);
        services.Setup(value => value.GetRequiredKeyedService(typeof(IRepository<Source>), "fallback")).Returns(fallback.Object);
        services.Setup(value => value.GetRequiredKeyedService(typeof(Widget), "primary")).Returns(new Widget("primary"));
        services.Setup(value => value.GetRequiredKeyedService(typeof(Widget), "fallback")).Returns(widget);
        var context = Context(work, services.Object);

        Assert.Same(fallback.Object, context.GetRequiredService<IRepository<Source>>("fallback"));
        Assert.Null(context.GetService<IRepository<Source>>());
        Assert.Same(widget, context.GetRequiredService<Widget>("fallback"));
        Assert.Null(context.GetService<Widget>());
        primary.VerifyNoOtherCalls();
        fallback.Verify(value => value.Join(work), Times.Once);
    }

    private sealed record Widget(string Name);

    [Fact]
    public void Repository_Returns_Joined_Registered_Repository() {
        var uow        = Mock.Of<IUnitOfWork>();
        var repository = new Mock<IRepository<SchemataProcess>>();
        var context    = Context(uow, new ServiceCollection().AddSingleton(repository.Object).BuildServiceProvider());

        var resolved = context.Repository<SchemataProcess>();

        Assert.Same(repository.Object, resolved);
        repository.Verify(r => r.Join(uow), Times.Once);
    }

    private static FlowTaskContext Context(IUnitOfWork uow, IServiceProvider services) {
        var process = new SchemataProcess { Name = "p1", CanonicalName = "processes/p1" };
        var token = new SchemataProcessToken {
            Name          = "t1",
            CanonicalName = "processes/p1/tokens/t1",
            Process       = "processes/p1",
            ScopeName     = string.Empty,
            StateName     = "s1",
        };
        return new(new(), process, token, FlowTestCreation.Context(uow, services));
    }

    public sealed class Source : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
    }


}
