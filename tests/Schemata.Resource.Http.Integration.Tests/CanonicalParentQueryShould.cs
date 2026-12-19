using System.Linq;
using LinqToDB;
using LinqToDB.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Xunit;

namespace Schemata.Resource.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class CanonicalParentQueryShould
{
    [Theory]
    [InlineData(false, "orgs/west/projects/alpha", "west")]
    [InlineData(false, "orgs/-/projects/alpha", "east,west")]
    [InlineData(false, "orgs/west/projects/-", "west")]
    [InlineData(false, "orgs/-/projects/-", "east,other-project,west")]
    [InlineData(true, "orgs/west/projects/alpha", "west")]
    [InlineData(true, "orgs/-/projects/alpha", "east,west")]
    [InlineData(true, "orgs/west/projects/-", "west")]
    [InlineData(true, "orgs/-/projects/-", "east,other-project,west")]
    public void Filter_The_Canonical_Parent_On_Each_Sqlite_Provider(bool linq, string parent, string expected) {
        Item[] rows = [
            new() { Id = 1, Org = "west", Project = "orgs/west/projects/alpha", Name = "west" },
            new() { Id = 2, Org = "east", Project = "orgs/east/projects/alpha", Name = "east" },
            new() { Id = 3, Org = "east", Project = "orgs/east/projects/beta", Name = "other-project" },
            new() { Id = 4, Org = "west", Project = "orgs/west/extra/projects/alpha", Name = "malformed" },
            new() { Id = 5, Org = "east", Name = "absent" },
            new() { Id = 6, Org = "west", Project = "orgs/east/projects/alpha", Name = "conflicting-scope" },
            new() { Id = 7, Org = "-", Project = "orgs/-/projects/alpha", Name = "wildcard-scope" },
            new() { Id = 8, Org = "west", Project = "orgs/west/projects/-", Name = "wildcard-project" },
            new() { Id = 9, Org = "west", Project = "orgs/west/projects/alpha/extra", Name = "extra-level" },
        ];

        Assert.Equal(expected.Split(','), Query(linq, parent, rows));
    }

    [Theory]
    [InlineData(false, "orgs/-/projects/alpha")]
    [InlineData(false, "orgs/west/projects/-")]
    [InlineData(false, "orgs/-/projects/-")]
    [InlineData(true, "orgs/-/projects/alpha")]
    [InlineData(true, "orgs/west/projects/-")]
    [InlineData(true, "orgs/-/projects/-")]
    public void Require_The_Stored_Reference_Ancestor_To_Match_On_Each_Sqlite_Provider(bool linq, string parent) {
        ReferencedItem[] rows = [
            new() { Id = 1, Org = "orgs/west", Project = "orgs/west/projects/alpha", Name = "west" },
            new() { Id = 2, Org = "orgs/east", Project = "orgs/west/projects/alpha", Name = "conflicting" },
            new() { Id = 3, Org = "orgs/-", Project = "orgs/-/projects/alpha", Name = "wildcard" },
            new() { Id = 4, Org = "orgs/west", Project = "orgs/west/projects/alpha/extra", Name = "malformed" },
        ];

        Assert.Equal(["west"], Query(linq, parent, rows));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void Omitted_Parent_Does_Not_Stand_For_An_Explicit_ReadAcross_Wildcard(string? parent) {
        Assert.Throws<ValidationException>(() => ResourceIdentifiers.ApplyParent(new ResourceRequestContainer<Item>(), parent));
    }

    private static string[] Query<T>(bool linq, string parent, T[] rows) where T : ItemBase {
        var container = new ResourceRequestContainer<T>();
        ResourceIdentifiers.ApplyParent(container, parent);

        string[] Names(IQueryable<T> query) {
            return container.Query(query).OrderBy(row => row.Name).Select(row => row.Name!).ToArray();
        }

        if (linq) {
            using var db = new DataConnection(new DataOptions().UseSQLite("Data Source=:memory:"));
            var table = db.CreateTable<T>();
            foreach (var row in rows) db.Insert(row);

            return Names(table);
        }

        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var context = new ItemContext<T>(new DbContextOptionsBuilder<ItemContext<T>>().UseSqlite(connection).Options);
        context.Database.EnsureCreated();
        context.Items.AddRange(rows);
        context.SaveChanges();

        return Names(context.Items);
    }

    [CanonicalName("orgs/{org}/projects/{project}/items/{item}")]
    [ReadAcross]
    public sealed class Item : ItemBase
    {
        public string? Org { get; set; }
    }

    [CanonicalName("orgs/{org}/projects/{project}/items/{item}")]
    [ReadAcross]
    public sealed class ReferencedItem : ItemBase
    {
        [ResourceReference]
        public string? Org { get; set; }
    }

    public abstract class ItemBase : ICanonicalName
    {
        public int Id { get; set; }

        [ResourceReference(typeof(Project))]
        public string? Project { get; set; }

        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    [CanonicalName("orgs/{org}/projects/{project}")]
    public sealed class Project : ICanonicalName
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    private sealed class ItemContext<T>(DbContextOptions<ItemContext<T>> options) : DbContext(options)
        where T : ItemBase
    {
        public DbSet<T> Items => Set<T>();
    }
}
