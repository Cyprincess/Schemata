using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Xunit;
using Index = Schemata.Abstractions.Entities.IndexAttribute;
using PrimaryKey = Schemata.Abstractions.Entities.PrimaryKeyAttribute;

namespace Schemata.Entity.EntityFrameworkCore.Integration.Tests;

[Trait("Category", "Integration")]
public class SchemataModelCustomizerShould : IAsyncLifetime
{
    private readonly string           _dbPath = $"{Guid.NewGuid():n}.db";
    private          ServiceProvider? _root;

    #region IAsyncLifetime Members

    public async Task InitializeAsync() {
        var services = new ServiceCollection();
        services.AddDbContextFactory<CustomizerDbContext>(options => {
            options.UseSqlite($"Data Source={_dbPath}");
            options.ReplaceService<IModelCustomizer, SchemataModelCustomizer>();
        });
        _root = services.BuildServiceProvider();

        using var scope = _root.CreateScope();
        var       db    = scope.ServiceProvider.GetRequiredService<CustomizerDbContext>();
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync() {
        if (_root is not null) {
            using (var scope = _root.CreateScope()) {
                var db = scope.ServiceProvider.GetRequiredService<CustomizerDbContext>();
                await db.Database.EnsureDeletedAsync();
            }

            await _root.DisposeAsync();
        }

        if (File.Exists(_dbPath)) {
            File.Delete(_dbPath);
        }
    }

    #endregion

    [Fact]
    public async Task JsonConverter_OnNullableValueDictionary_Roundtrips() {
        Guid bookUid;
        {
            using var scope = _root!.CreateScope();
            var       db    = scope.ServiceProvider.GetRequiredService<CustomizerDbContext>();

            var book = new Book {
                Uid           = Guid.NewGuid(),
                Name          = "nullable-dict-test",
                CanonicalName = "books/nullable-dict-test",
                Annotations = new() {
                    ["language"] = "fr",
                    ["origin"]   = null,
                },
            };
            db.Books.Add(book);
            await db.SaveChangesAsync();
            bookUid = book.Uid;
        }

        {
            using var scope = _root!.CreateScope();
            var       db    = scope.ServiceProvider.GetRequiredService<CustomizerDbContext>();
            var       found = await db.Books.FindAsync(bookUid);
            Assert.NotNull(found);
            Assert.NotNull(found.Annotations);
            Assert.Equal("fr", found.Annotations!["language"]);
            Assert.Null(found.Annotations["origin"]);
        }
    }

    [Fact]
    public async Task JsonConverter_OnInterfaceCollectionString_Roundtrips() {
        Guid bookUid;
        {
            using var scope = _root!.CreateScope();
            var       db    = scope.ServiceProvider.GetRequiredService<CustomizerDbContext>();

            var book = new Book {
                Uid           = Guid.NewGuid(),
                Name          = "interface-list-test",
                CanonicalName = "books/interface-list-test",
                Aliases       = ["les-mis", "the-miserables"],
            };
            db.Books.Add(book);
            await db.SaveChangesAsync();
            bookUid = book.Uid;
        }

        {
            using var scope = _root!.CreateScope();
            var       db    = scope.ServiceProvider.GetRequiredService<CustomizerDbContext>();
            var       found = await db.Books.FindAsync(bookUid);
            Assert.NotNull(found);
            Assert.NotNull(found.Aliases);
            Assert.Equal(["les-mis", "the-miserables"], found.Aliases!);
        }
    }

    [Fact]
    public async Task JsonConverter_OnDictionaryStringInt_InPlaceMutationPersists() {
        Guid bookUid;
        {
            using var scope = _root!.CreateScope();
            var       db    = scope.ServiceProvider.GetRequiredService<CustomizerDbContext>();

            var book = new Book {
                Uid           = Guid.NewGuid(),
                Name          = "int-dict-mutation-test",
                CanonicalName = "books/int-dict-mutation-test",
                Counters = new() {
                    ["views"] = 1,
                },
            };
            db.Books.Add(book);
            await db.SaveChangesAsync();
            bookUid = book.Uid;
        }

        {
            using var scope = _root!.CreateScope();
            var       db    = scope.ServiceProvider.GetRequiredService<CustomizerDbContext>();
            var       found = await db.Books.FindAsync(bookUid);
            Assert.NotNull(found);
            Assert.NotNull(found.Counters);

            found.Counters!["views"] = 2;
            await db.SaveChangesAsync();
        }

        {
            using var scope = _root!.CreateScope();
            var       db    = scope.ServiceProvider.GetRequiredService<CustomizerDbContext>();
            var       found = await db.Books.FindAsync(bookUid);
            Assert.NotNull(found);
            Assert.Equal(2, found.Counters!["views"]);
        }
    }

    [Fact]
    public async Task JsonConverter_OnEnumCollectionAndDictionary_Roundtrips() {
        Guid bookUid;
        {
            using var scope = _root!.CreateScope();
            var       db    = scope.ServiceProvider.GetRequiredService<CustomizerDbContext>();

            var book = new Book {
                Uid           = Guid.NewGuid(),
                Name          = "enum-test",
                CanonicalName = "books/enum-test",
                Genres        = [Book.Shelf.Fiction, Book.Shelf.Science],
                ShelfByName   = new() { ["primary"] = Book.Shelf.History },
            };
            db.Books.Add(book);
            await db.SaveChangesAsync();
            bookUid = book.Uid;
        }

        {
            using var scope = _root!.CreateScope();
            var       db    = scope.ServiceProvider.GetRequiredService<CustomizerDbContext>();
            var       found = await db.Books.FindAsync(bookUid);
            Assert.NotNull(found);
            Assert.Equal([Book.Shelf.Fiction, Book.Shelf.Science], found.Genres!);
            Assert.Equal(Book.Shelf.History, found.ShelfByName!["primary"]);
        }
    }

    [Fact]
    public async Task ByteArray_Persists_As_Native_Binary_And_Reloads_Exactly() {
        var root = _root!;
        var uid = Guid.NewGuid();
        byte[] payload = [0, 128, 255];
        using (var scope = root.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<CustomizerDbContext>();
            db.Books.Add(new Book { Uid = uid, Payload = payload });
            await db.SaveChangesAsync();
        }

        using var readScope = root.CreateScope();
        var reader = readScope.ServiceProvider.GetRequiredService<CustomizerDbContext>();
        Assert.Equal(payload, (await reader.Books.FindAsync(uid))?.Payload);

        var format = await reader.Database.SqlQuery<string>($"SELECT typeof(Payload) AS \"Value\" FROM Books WHERE Uid = {uid}").SingleAsync();
        Assert.Equal("blob", format);
    }

    [Fact]
    public void Index_Declarations_Shadow_Only_The_Same_Property_List_On_A_Subtype_Table() {
        using var scope = _root!.CreateScope();
        var       db    = scope.ServiceProvider.GetRequiredService<CustomizerDbContext>();

        var derived = db.Model.FindEntityType(typeof(ShadowedTenantRow))!;
        var key     = FindIndex(derived.GetIndexes(), nameof(ShadowedRow.Key));
        Assert.True(key.IsUnique);
        Assert.Equal("TenantUid IS NULL", key.GetFilter());

        var tenantKey = FindIndex(derived.GetIndexes(), nameof(ShadowedTenantRow.TenantUid), nameof(ShadowedRow.Key));
        Assert.True(tenantKey.IsUnique);
        Assert.Equal("TenantUid IS NOT NULL", tenantKey.GetFilter());

        var name = FindIndex(derived.GetIndexes(), nameof(ShadowedRow.Name));
        Assert.True(name.IsUnique);
        Assert.Null(name.GetFilter());

        Assert.NotNull(FindIndex(derived.GetIndexes(), nameof(ShadowedRow.Subject), nameof(ShadowedRow.Process)));
        Assert.NotNull(FindIndex(derived.GetIndexes(), nameof(ShadowedTenantRow.TenantUid), nameof(ShadowedRow.Subject), nameof(ShadowedRow.Process)));

        var root = db.Model.FindEntityType(typeof(ShadowedRow))!;
        var rootKey = FindIndex(root.GetIndexes(), nameof(ShadowedRow.Key));
        Assert.True(rootKey.IsUnique);
        Assert.Null(rootKey.GetFilter());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Derived_Filtered_Unique_Indexes_Reject_Only_A_Duplicate_In_The_Same_Partition(bool host) {
        var selected = host ? (Guid?)null : Guid.NewGuid();
        var other = Guid.NewGuid();
        var first = Guid.NewGuid();
        var neighbor = Guid.NewGuid();
        var duplicate = Guid.NewGuid();

        using (var write = _root!.CreateScope()) {
            var db = write.ServiceProvider.GetRequiredService<CustomizerDbContext>();
            db.ShadowedTenantRows.AddRange(
                new ShadowedTenantRow { Uid = first, Name = "first", Key = "same", TenantUid = selected },
                new ShadowedTenantRow { Uid = neighbor, Name = "other", Key = "same", TenantUid = other });
            await db.SaveChangesAsync();

            db.ShadowedTenantRows.Add(new() { Uid = duplicate, Name = "duplicate", Key = "same", TenantUid = selected });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }

        using var read = _root!.CreateScope();
        var reader = read.ServiceProvider.GetRequiredService<CustomizerDbContext>();
        var stored = await reader.ShadowedTenantRows.Where(row => row.Key == "same").ToListAsync();
        Assert.Equal(2, stored.Count);
        Assert.Equal(first, Assert.Single(stored, row => row.TenantUid == selected).Uid);
        Assert.Equal(neighbor, Assert.Single(stored, row => row.TenantUid == other).Uid);
    }

    [Fact]
    public async Task Derived_Nonunique_Index_Admits_Duplicate_Keys_In_Host_And_Tenant_Partitions() {
        const string key = "shared-request";
        var partitions = new (Guid? TenantUid, Guid[] Uids)[] {
            (null, [Guid.NewGuid(), Guid.NewGuid()]),
            (Guid.NewGuid(), [Guid.NewGuid(), Guid.NewGuid()]),
        };

        foreach (var (tenantUid, uids) in partitions) {
            foreach (var uid in uids) {
                using var write = _root!.CreateScope();
                var db = write.ServiceProvider.GetRequiredService<CustomizerDbContext>();
                db.NonUniqueTenantRows.Add(new() { Uid = uid, Key = key, TenantUid = tenantUid, Name = uid.ToString("n") });
                await db.SaveChangesAsync();
            }
        }

        using var read = _root!.CreateScope();
        var reader = read.ServiceProvider.GetRequiredService<CustomizerDbContext>();
        foreach (var (tenantUid, uids) in partitions) {
            var stored = await reader.NonUniqueTenantRows
                .Where(row => row.Key == key && row.TenantUid == tenantUid)
                .Select(row => row.Uid).ToListAsync();
            Assert.Equal(uids.Order(), stored.Order());
        }
    }

    private static Microsoft.EntityFrameworkCore.Metadata.IIndex FindIndex(IEnumerable<Microsoft.EntityFrameworkCore.Metadata.IIndex> indexes, params string[] properties) {
        return Assert.Single(indexes, index => index.Properties.Select(property => property.Name).SequenceEqual(properties));
    }

    #region Nested type: Book

    public sealed class Book : IIdentifier, ICanonicalName
    {
        public Dictionary<string, string?>? Annotations { get; set; }
        public ICollection<string>?         Aliases     { get; set; }
        public Dictionary<string, int>?     Counters    { get; set; }
        public List<Shelf>?                 Genres      { get; set; }
        public Dictionary<string, Shelf>?   ShelfByName { get; set; }
        public byte[]?                      Payload     { get; set; }

        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }

        public Guid Uid { get; set; }

        public enum Shelf
        {
            Fiction,
            History,
            Science,
        }
    }

    #endregion

    #region Nested type: ShadowedRow

    [Table("ShadowedRows")]
    [PrimaryKey(nameof(Uid))]
    [Index(nameof(Name), IsUnique = true)]
    [Index(nameof(Key), IsUnique = true)]
    [Index(nameof(Subject), nameof(Process))]
    public class ShadowedRow : IIdentifier
    {
        public Guid    Uid     { get; set; }
        public string? Name    { get; set; }
        public string? Key     { get; set; }
        public string? Subject { get; set; }
        public string? Process { get; set; }
    }

    #endregion

    #region Nested type: ShadowedTenantRow

    [Table("ShadowedTenantRows")]
    [PrimaryKey(nameof(Uid))]
    [Index(nameof(Key), IsUnique = true, Filter = "TenantUid IS NULL")]
    [Index(nameof(TenantUid), nameof(Key), IsUnique = true, Filter = "TenantUid IS NOT NULL")]
    [Index(nameof(TenantUid), nameof(Subject), nameof(Process))]
    public class ShadowedTenantRow : ShadowedRow
    {
        public Guid? TenantUid { get; set; }
    }

    #endregion

    [Table("NonUniqueTenantRows")]
    [Index(nameof(Key), Filter = "TenantUid IS NULL")]
    [Index(nameof(TenantUid), nameof(Key), Filter = "TenantUid IS NOT NULL")]
    public sealed class NonUniqueTenantRow : ShadowedRow
    {
        public Guid? TenantUid { get; set; }
    }

    #region Nested type: CustomizerDbContext

    public sealed class CustomizerDbContext : DbContext
    {
        public CustomizerDbContext(DbContextOptions<CustomizerDbContext> options) : base(options) { }

        public DbSet<Book> Books { get; set; } = null!;

        public DbSet<ShadowedRow>       ShadowedRows       { get; set; } = null!;
        public DbSet<ShadowedTenantRow> ShadowedTenantRows { get; set; } = null!;
        public DbSet<NonUniqueTenantRow> NonUniqueTenantRows { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder) {
            modelBuilder.Entity<Book>().HasKey(b => b.Uid);
            modelBuilder.Entity<ShadowedTenantRow>().HasBaseType((Type?)null);
            modelBuilder.Entity<NonUniqueTenantRow>().HasBaseType((Type?)null);
        }
    }

    #endregion
}
