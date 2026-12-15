using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Core.Building;
using Xunit;

namespace Schemata.Core.Tests.Building;

[Trait("Layer", "Unit")]
public class DefaultResourceTypeResolverShould
{
    [Fact]
    public void ResolveCollection_MapsCollectionToEntity() {
        var resolver = Resolver();

        Assert.Equal(typeof(TrashStudent), resolver.ResolveCollection("trashStudents"));
        Assert.Equal(typeof(Student), resolver.ResolveCollection("students"));
    }

    [Fact]
    public void ResolveCollection_ReturnsNull_ForUnknown() {
        Assert.Null(Resolver().ResolveCollection("unknown"));
    }

    [Fact]
    public void Resolve_MatchesFullCanonicalName() {
        var resolver = Resolver();

        Assert.Equal(typeof(TrashStudent), resolver.Resolve("trashStudents/abc"));
        Assert.Equal(typeof(Student), resolver.Resolve("students/xyz"));
    }

    [Fact]
    public void Resolve_FallsBackToBareCollection() {
        Assert.Equal(typeof(TrashStudent), Resolver().Resolve("trashStudents"));
    }

    [Fact]
    public void Resolve_ReturnsNull_ForEmptyOrUnmatched() {
        var resolver = Resolver();

        Assert.Null(resolver.Resolve(""));
        Assert.Null(resolver.Resolve("nope/abc"));
    }

    [Fact]
    public void Resolve_MatchesNestedCanonicalName() {
        var resolver = Resolver(typeof(Book));

        Assert.Equal(typeof(Book), resolver.Resolve("publishers/acme/books/les-miserables"));
    }

    [Fact]
    public void Resolve_RejectsCanonicalName_WithWrongSegmentCount() {
        var resolver = Resolver(typeof(Book));

        Assert.Null(resolver.Resolve("publishers/acme/books"));
        Assert.Null(resolver.Resolve("publishers/acme/books/x/y"));
    }

    [Fact]
    public void Resolve_IsCaseInsensitive_ForLiteralSegments() {
        var resolver = Resolver();

        Assert.Equal(typeof(Student), resolver.Resolve("STUDENTS/xyz"));
        Assert.Equal(typeof(Student), resolver.Resolve("Students/xyz"));
    }

    [Fact]
    public void Resolve_PrefersLiteralBranch_OverPlaceholder() {
        var resolver = Resolver(typeof(TenantUser), typeof(GlobalSetting));

        Assert.Equal(typeof(GlobalSetting), resolver.Resolve("tenants/global/settings/timezone"));
    }

    [Fact]
    public void Resolve_BacktracksToPlaceholder_WhenLiteralPathDeadEnds() {
        var resolver = Resolver(typeof(TenantUser), typeof(GlobalSetting));

        // "global" matches the literal branch first, but "users" has no child there,
        // so the walker must backtrack to the placeholder branch under "tenants".
        Assert.Equal(typeof(TenantUser), resolver.Resolve("tenants/global/users/alice"));
    }

    [Fact]
    public void Resolve_HandlesAdjacentSlashes_AsUnmatched() {
        var resolver = Resolver();

        Assert.Null(resolver.Resolve("students//xyz"));
    }

    [Fact]
    public void AddSchemata_RegistersDefaultResourceTypeResolver() {
        var services = new ServiceCollection();
        services.AddSchemata(new ConfigurationBuilder().Build(), new FakeEnvironment(), builder => {
            var registry = ResourceRegistry.GetOrAdd(builder.Options, builder.Services);
            registry.Add(new(typeof(Student)), []);
        });

        using var provider = services.BuildServiceProvider();
        var resolver = provider.GetRequiredService<IResourceTypeResolver>();

        Assert.IsType<DefaultResourceTypeResolver>(resolver);
        Assert.Equal(typeof(Student), resolver.Resolve("students/xyz"));
    }

    [Fact]
    public void AddSchemata_WithoutCallbacks_RegistersDefaultResourceTypeResolver() {
        var services = new ServiceCollection();
        services.AddSchemata(new ConfigurationBuilder().Build(), new FakeEnvironment());

        using var provider = services.BuildServiceProvider();
        Assert.IsType<DefaultResourceTypeResolver>(provider.GetService<IResourceTypeResolver>());
    }

    private static IResourceTypeResolver Resolver(params Type[] additional) {
        var registry = new ResourceRegistry();
        registry.Add(new(typeof(TrashStudent)), []);
        registry.Add(new(typeof(Student)), []);
        foreach (var type in additional) {
            registry.Add(new(type), []);
        }

        return new DefaultResourceTypeResolver(registry);
    }

    [CanonicalName("students/{student}")]
    private sealed class Student;

    [CanonicalName("trashStudents/{trashStudent}")]
    private sealed class TrashStudent;

    [CanonicalName("publishers/{publisher}/books/{book}")]
    private sealed class Book;

    [CanonicalName("tenants/{tenant}/users/{user}")]
    private sealed class TenantUser;

    [CanonicalName("tenants/global/settings/{setting}")]
    private sealed class GlobalSetting;

    private sealed class FakeEnvironment : Microsoft.AspNetCore.Hosting.IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Test";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = ".";
        public string EnvironmentName { get; set; } = Environments.Development;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = ".";
    }
}
