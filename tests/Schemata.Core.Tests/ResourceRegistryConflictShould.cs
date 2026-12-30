using System;
using Schemata.Abstractions.Entities;
using Schemata.Core.Building;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Security.Skeleton.Entities;
using Xunit;

namespace Schemata.Core.Tests;

public class ResourceRegistryConflictShould
{
    [Fact]
    public void Registration_Rejects_Duplicate_Canonical_Pattern() {
        var registry = Registry(typeof(Student));

        var error = Assert.Throws<InvalidOperationException>(() => registry.Add(new(typeof(StudentAlias)), []));

        Assert.Contains("canonical pattern", error.Message, StringComparison.Ordinal);
        Assert.Contains(typeof(Student).FullName!, error.Message, StringComparison.Ordinal);
        Assert.Contains(typeof(StudentAlias).FullName!, error.Message, StringComparison.Ordinal);
        Assert.Same(registry.GetResource(typeof(Student)), Assert.Single(registry.Resources));
    }

    [Theory]
    [InlineData(typeof(RenamedPlaceholderStudent))]
    [InlineData(typeof(CaseVariantStudent))]
    public void Registration_Rejects_Pattern_That_Normalizes_To_A_Registered_One(Type conflicting) {
        var registry = Registry(typeof(Student));

        var error = Assert.Throws<InvalidOperationException>(() => registry.Add(new(conflicting), []));

        Assert.Contains("canonical pattern", error.Message, StringComparison.Ordinal);
        Assert.Contains(typeof(Student).FullName!, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Registration_Rejects_Duplicate_Collection_Name() {
        var registry = Registry(typeof(Student));

        var error = Assert.Throws<InvalidOperationException>(() => registry.Add(new(typeof(EnrolledStudent)), []));

        Assert.Contains("collection name 'students'", error.Message, StringComparison.Ordinal);
        Assert.Contains(typeof(Student).FullName!, error.Message, StringComparison.Ordinal);
        Assert.Same(registry.GetResource(typeof(Student)), Assert.Single(registry.Resources));
    }

    [Fact]
    public void Rejected_Registration_Does_Not_Claim_A_Pattern() {
        var registry = Registry(typeof(Student));
        Assert.Throws<InvalidOperationException>(() => registry.Add(new(typeof(EnrolledStudent)), []));

        var error = Assert.Throws<InvalidOperationException>(() => registry.Add(new(typeof(EnrolledStudent)), []));

        Assert.Contains("collection name", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("canonical pattern", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rejected_Pattern_Does_Not_Claim_Its_Collection() {
        var registry = Registry(typeof(Student));
        Assert.Throws<InvalidOperationException>(() => registry.Add(new(typeof(CaseVariantStudent)), []));

        registry.Add(new(typeof(NestedCaseVariantStudent)), []);

        Assert.Collection(registry.Resources,
            current => Assert.Equal(typeof(Student), current.Entity),
            current => Assert.Equal(typeof(NestedCaseVariantStudent), current.Entity));
    }

    [Fact]
    public void Registration_Rejects_Authorization_And_Flow_Token_Collections() {
        var registry = Registry(typeof(SchemataToken));

        var error = Assert.Throws<InvalidOperationException>(() => registry.Add(new(typeof(SchemataProcessToken)), []));

        Assert.Contains("collection name 'tokens'", error.Message, StringComparison.Ordinal);
        Assert.Contains(typeof(SchemataToken).FullName!, error.Message, StringComparison.Ordinal);
        Assert.Contains("tokens/{token}", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Registration_Allows_Repeated_Registration_Of_One_Entity() {
        var registry = Registry(typeof(Student));

        registry.Add(new(typeof(Student)) { Endpoints = ["Http"] }, []);

        var registration = Assert.Single(registry.Resources);
        Assert.Equal(typeof(Student), registration.Entity);
        Assert.True(registration.IsEndpointEnabled("Http"));
        Assert.True(registration.IsEndpointEnabled("Grpc"));
    }

    private static ResourceRegistry Registry(params Type[] entities) {
        var registry = new ResourceRegistry();
        foreach (var entity in entities) {
            registry.Add(new(entity), []);
        }

        return registry;
    }

    [CanonicalName("students/{student}")]
    private sealed class StudentAlias
    {
        public string? Name { get; set; }
    }

    [CanonicalName("students/{studentId}")]
    private sealed class RenamedPlaceholderStudent
    {
        public string? Name { get; set; }
    }

    [CanonicalName("Students/{student}")]
    private sealed class CaseVariantStudent
    {
        public string? Name { get; set; }
    }

    [CanonicalName("schools/{school}/students/{student}")]
    private sealed class EnrolledStudent
    {
        public string? School { get; set; }
        public string? Name   { get; set; }
    }

    [CanonicalName("schools/{school}/Students/{student}")]
    private sealed class NestedCaseVariantStudent
    {
        public string? School { get; set; }
        public string? Name   { get; set; }
    }

    [CanonicalName("students/{student}")]
    private sealed class Student;
}
