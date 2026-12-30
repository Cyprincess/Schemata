using System.Collections.Generic;
using System.Linq;
using Schemata.Abstractions;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Xunit;

namespace Schemata.Common.Tests;

[Trait("Category", "Unit")]
public sealed class CanonicalParentReferenceShould
{
    [Fact]
    public void Build_The_Name_From_The_Canonical_Parent_Without_Repeating_Its_Collection() {
        var descriptor = ResourceNameDescriptor.ForType<ReferencedItem>();
        var item = new ReferencedItem { Name = "item", Parent = "parents/one" };

        Assert.Equal("parents/one/items/item", descriptor.Resolve(item));
    }

    [Fact]
    public void Bind_The_Route_Parent_As_A_Canonical_Reference() {
        var descriptor = ResourceNameDescriptor.ForType<ReferencedItem>();
        var item = new ReferencedItem { Name = "item", Parent = "parents/one" };
        var route = new Dictionary<string, object?> { ["parent"] = "two" };

        descriptor.SetParentFromRouteValues(item, route);

        Assert.Equal("parents/two", item.Parent);
        Assert.Equal("parents/two/items/item", descriptor.Resolve(item));
    }

    [Fact]
    public void Select_The_Exact_Canonical_Parent_Through_Get_And_List() {
        var wanted = new ReferencedItem { Name = "same", Parent = "parents/one" };
        var rows = new ReferencedItem[] {
            wanted,
            new() { Name = "same", Parent = "parents/two" },
            new() { Name = "same", Parent = "one" },
            new() { Name = "other", Parent = "parents/one" },
        };
        var get = new ResourceRequestContainer<ReferencedItem>();
        var list = new ResourceRequestContainer<ReferencedItem>();

        ResourceIdentifiers.Apply(get, "parents/one/items/same");
        ResourceIdentifiers.ApplyParent(list, "parents/one");

        Assert.Same(wanted, Assert.Single(get.Query(rows.AsQueryable())));
        Assert.Equal(new[] { wanted, rows[3] }, list.Query(rows.AsQueryable()));
    }

    [Fact]
    public void Bind_A_Nested_Canonical_Reference_Without_Changing_Raw_Ancestor_Storage() {
        var descriptor = ResourceNameDescriptor.ForType<ProjectItem>();
        var item = new ProjectItem { Name = "item" };
        var route = new Dictionary<string, object?> { ["org"] = "west", ["project"] = "alpha" };

        descriptor.SetParentFromRouteValues(item, route);

        Assert.Equal("west", item.Org);
        Assert.Equal("orgs/west/projects/alpha", item.Project);
        Assert.Equal("orgs/west/projects/alpha/items/item", descriptor.Resolve(item));
    }

    [Fact]
    public void Get_Does_Not_Match_A_Nested_Reference_From_Another_Branch() {
        var wanted = new ProjectItem { Org = "west", Project = "orgs/west/projects/alpha", Name = "item" };
        var rows = new ProjectItem[] {
            wanted,
            new() { Org = "west", Project = "orgs/east/projects/alpha", Name = "item" },
            new() { Org = "east", Project = "orgs/west/projects/alpha", Name = "item" },
        };
        var get = new ResourceRequestContainer<ProjectItem>();

        ResourceIdentifiers.Apply(get, "orgs/west/projects/alpha/items/item");

        Assert.Same(wanted, Assert.Single(get.Query(rows.AsQueryable())));
    }

    [Fact]
    public void List_Retains_The_Concrete_Nested_Parent_When_An_Ancestor_Is_Wildcarded() {
        var west = new ProjectItem { Org = "west", Project = "orgs/west/projects/alpha", Name = "item" };
        var east = new ProjectItem { Org = "east", Project = "orgs/east/projects/alpha", Name = "item" };
        var rows = new ProjectItem[] {
            west,
            east,
            new() { Org = "east", Project = "orgs/east/projects/beta", Name = "item" },
            new() { Org = "west", Project = "orgs/east/projects/alpha", Name = "item" },
            new() { Org = "-", Project = "orgs/-/projects/alpha", Name = "item" },
            new() { Org = "west/extra", Project = "orgs/west/extra/projects/alpha", Name = "item" },
            new() { Org = "west", Project = "orgs/west/extra/projects/alpha", Name = "item" },
            new() { Org = "west", Project = "other/west/projects/alpha", Name = "item" },
            new() { Org = "west", Name = "item" },
        };
        var list = new ResourceRequestContainer<ProjectItem>();

        ResourceIdentifiers.ApplyParent(list, "orgs/-/projects/alpha");

        Assert.Equal(new[] { west, east }, list.Query(rows.AsQueryable()));
    }

    [Fact]
    public void List_Retains_The_Concrete_Ancestor_When_The_Reference_Leaf_Is_Wildcarded() {
        var wanted = new ProjectItem { Org = "west", Project = "orgs/west/projects/alpha", Name = "item" };
        var rows = new ProjectItem[] {
            wanted,
            new() { Org = "west", Project = "orgs/east/projects/alpha", Name = "item" },
            new() { Org = "west", Project = "orgs/west/projects/-", Name = "item" },
            new() { Org = "west", Project = "orgs/west/projects/ ", Name = "item" },
        };
        var list = new ResourceRequestContainer<ProjectItem>();

        ResourceIdentifiers.ApplyParent(list, "orgs/west/projects/-");

        Assert.Same(wanted, Assert.Single(list.Query(rows.AsQueryable())));
    }

    [Theory]
    [InlineData("orgs/-/projects/alpha")]
    [InlineData("orgs/west/projects/-")]
    [InlineData("orgs/-/projects/-")]
    public void Match_Only_Concrete_Consistent_Paths_With_A_Reference_Ancestor(string parent) {
        var wanted = new FullyReferencedItem { Org = "orgs/west", Project = "orgs/west/projects/alpha" };
        var rows = new FullyReferencedItem[] {
            wanted,
            new() { Org = "orgs/west", Project = "orgs/east/projects/alpha" },
            new() { Org = "orgs/-", Project = "orgs/-/projects/alpha" },
            new() { Org = "orgs/west", Project = "orgs/west/projects/-" },
            new() { Org = "orgs/west", Project = "orgs/west/projects/" },
            new() { Org = "orgs/west", Project = "orgs/west/projects/alpha/extra" },
            new() { Org = "other/west", Project = "other/west/projects/alpha" },
        };
        var query = new ResourceRequestContainer<FullyReferencedItem>();

        ResourceIdentifiers.ApplyParent(query, parent);

        Assert.Same(wanted, Assert.Single(query.Query(rows.AsQueryable())));
    }

    [Theory]
    [InlineData("direct", "parent")]
    [InlineData("get", "name")]
    [InlineData("list", "parent")]
    public void Reject_ReadAcross_Without_OptIn_At_Every_Query_Boundary(string operation, string field) {
        var descriptor = ResourceNameDescriptor.ForType<ReferencedItem>();
        var query = new ResourceRequestContainer<ReferencedItem>();

        var error = Assert.Throws<ValidationException>(() => {
            switch (operation) {
                case "direct":
                    descriptor.BuildParentPredicate<ReferencedItem>(new() { ["parent"] = "-" });
                    break;
                case "get":
                    ResourceIdentifiers.Apply(query, "parents/-/items/item");
                    break;
                default:
                    ResourceIdentifiers.ApplyParent(query, "parents/-");
                    break;
            }
        });

        var violation = Assert.Single(Assert.Single(error.Details!.OfType<BadRequestDetail>()).FieldViolations!);
        Assert.Equal(SchemataResources.CROSS_PARENT_UNSUPPORTED, violation.Reason);
        Assert.Equal(field, violation.Field);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void Omitted_Parent_Does_Not_Stand_For_An_Explicit_ReadAcross_Wildcard(string? parent) {
        var error = Assert.Throws<ValidationException>(
            () => ResourceIdentifiers.ApplyParent(new ResourceRequestContainer<ProjectItem>(), parent));

        var violation = Assert.Single(Assert.Single(error.Details!.OfType<BadRequestDetail>()).FieldViolations!);
        Assert.Equal("parent", violation.Field);
        Assert.Equal(SchemataResources.INVALID_PARENT, violation.Reason);
    }

    [Fact]
    public void Reject_A_Canonical_Reference_That_Contradicts_The_Ancestor_Field() {
        var descriptor = ResourceNameDescriptor.ForType<ProjectItem>();
        var item = new ProjectItem { Org = "west", Project = "orgs/east/projects/alpha", Name = "item" };

        Assert.Throws<ValidationException>(() => descriptor.Resolve(item));
    }

    [Fact]
    public void Ordinary_Leaf_Parent_And_Unrelated_Reference_Keep_Their_Own_Semantics() {
        var descriptor = ResourceNameDescriptor.ForType<LeafItem>();
        var item = new LeafItem { Name = "item", Parent = "one", Related = "parents/other" };
        Assert.Equal("parents/one/items/item", descriptor.Resolve(item));
        Assert.True(descriptor.BuildParentPredicate<LeafItem>(new() { ["parent"] = "one" })!.Compile()(item));
        descriptor.SetParentFromRouteValues(item, new Dictionary<string, object?> { ["parent"] = "two" });
        Assert.Equal("two", item.Parent);
        Assert.Equal("parents/other", item.Related);
    }

    [Theory]
    [InlineData(null, SchemataResources.NOT_EMPTY)]
    [InlineData("", SchemataResources.NOT_EMPTY)]
    [InlineData("   ", SchemataResources.NOT_EMPTY)]
    [InlineData("one", SchemataResources.INVALID_PARENT)]
    [InlineData("other/one", SchemataResources.INVALID_PARENT)]
    [InlineData("Parents/one", SchemataResources.INVALID_PARENT)]
    [InlineData("parents/", SchemataResources.INVALID_PARENT)]
    [InlineData("parents/-", SchemataResources.INVALID_PARENT)]
    [InlineData("parents/one/extra", SchemataResources.INVALID_PARENT)]
    public void Reject_An_Invalid_Stored_Parent_Reference_Without_Rewriting_It(string? parent, string reason) {
        var item = new ReferencedItem { Name = "item", Parent = parent };
        var exception = Assert.Throws<ValidationException>(() => ResourceNameDescriptor.ForType<ReferencedItem>().Resolve(item));

        var details = Assert.Single(exception.Details!.OfType<BadRequestDetail>());
        var field = Assert.Single(details.FieldViolations!);
        Assert.Equal("parent", field.Field);
        Assert.Equal(reason, field.Reason);
        Assert.Equal(parent, item.Parent);
    }

    [Theory]
    [InlineData("one/extra", "item")]
    [InlineData("one", "item/extra")]
    public void Reject_Slashes_In_Unannotated_Identity_Segments(string parent, string name) {
        var descriptor = ResourceNameDescriptor.ForType<LeafItem>();

        Assert.Throws<ValidationException>(() => descriptor.Resolve(new LeafItem { Name = name, Parent = parent }));
    }

    [CanonicalName("parents/{id}")]
    private sealed class ParentResource : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
    }

    [CanonicalName("parents/{parent}/items/{item}")]
    private sealed class ReferencedItem : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
        [ResourceReference(typeof(ParentResource))]
        public string? Parent { get; set; }
    }

    [CanonicalName("orgs/{organization}/projects/{id}")]
    private sealed class ProjectResource : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
    }

    [ReadAcross]
    [CanonicalName("orgs/{org}/projects/{project}/items/{item}")]
    private sealed class ProjectItem : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
        public string? Org { get; set; }

        [ResourceReference(typeof(ProjectResource))]
        public string? Project { get; set; }
    }

    [ReadAcross]
    [CanonicalName("orgs/{org}/projects/{project}/items/{item}")]
    private sealed class FullyReferencedItem : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }

        [ResourceReference]
        public string? Org { get; set; }

        [ResourceReference(typeof(ProjectResource))]
        public string? Project { get; set; }
    }

    [CanonicalName("parents/{parent}/items/{item}")]
    private sealed class LeafItem : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
        public string? Parent { get; set; }
        [ResourceReference(typeof(ParentResource))]
        public string? Related { get; set; }
    }
}
