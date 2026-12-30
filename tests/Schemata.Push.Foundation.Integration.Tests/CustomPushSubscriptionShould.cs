using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.LinqToDB;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Dispatch;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Foundation.Builders;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;
using Schemata.Push.Foundation.Integration.Tests.Fixtures;
using Xunit;
using IndexAttribute = Schemata.Abstractions.Entities.IndexAttribute;
using TableAttribute = System.ComponentModel.DataAnnotations.Schema.TableAttribute;

namespace Schemata.Push.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class CustomPushSubscriptionShould
{
    [Fact]
    public async Task Persists_A_Built_In_Subscription_When_No_Entity_Is_Selected() {
        var fixture = new EfCorePushSubscriptionFixture();
        try {
            await fixture.InitializeAsync();
            var added = Assert.IsType<SchemataPushSubscription>(await fixture.AddAsync(new("users/one", "email", "primary")));
            var persisted = Assert.Single(await fixture.SubscriptionsAsync());
            Assert.Equal("pushSubscriptions/subscription-1", persisted.CanonicalName);
            Assert.Equal(added.Uid, persisted.Uid);
            Assert.Equal("users/one", persisted.Owner);
            Assert.Equal("email", persisted.Provider);
            Assert.Equal("primary", persisted.ProviderKey);
            Assert.NotEqual(Guid.Empty, persisted.BindingVersion);
        } finally {
            await fixture.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Add_Get_Exists_And_Remove_The_Custom_Subscription(bool linq) {
        await using var host = await Host.CreateAsync(linq);

        using (var scope = host.Services.CreateScope()) {
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            var created = await dispatcher.SendAsync<AddPushSubscriptionRequest, SchemataPushSubscription?>(
                new("owners/one", "email", "primary", new Dictionary<string, string?> { ["locale"] = "en" }));

            var custom = Assert.IsType<CustomPushSubscription>(created);
            var originalUid     = custom.Uid;
            var originalVersion = custom.BindingVersion;
            Assert.NotEqual(Guid.Empty, originalVersion);
            Assert.Equal("customPushSubscriptions/custom-1", custom.CanonicalName);
            Assert.Equal("en", custom.Metadata!["locale"]);

            var repeated = await dispatcher.SendAsync<AddPushSubscriptionRequest, SchemataPushSubscription?>(
                new("owners/one", "email", "primary"));
            Assert.NotNull(repeated);
            Assert.Equal(originalUid, repeated.Uid);
            Assert.Equal(originalVersion, repeated.BindingVersion);

            var page = await dispatcher.SendAsync<GetPushSubscriptionsQuery, PushSubscriptionPage<SchemataPushSubscription>>(
                new("owners/one"));
            Assert.IsType<CustomPushSubscription>(Assert.Single(page.Subscriptions));
            Assert.Null(page.NextPageToken);

            Assert.True(await dispatcher.SendAsync<ExistsPushSubscriptionQuery, bool>(new("owners/one", "email", "primary")));
            Assert.False(await dispatcher.SendAsync<ExistsPushSubscriptionQuery, bool>(new("owners/one", "email", "other")));
        }

        Guid versionBeforeDelete;
        using (var scope = host.Services.CreateScope()) {
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<CustomPushSubscription>>();
            var existing   = await repository.SingleOrDefaultAsync(
                query => query.Where(row => row.Owner == "owners/one" && row.ProviderKey == "primary"),
                default,
                new QueryOptions(IgnoreCache: true));
            Assert.NotNull(existing);
            versionBeforeDelete = existing.BindingVersion;
            existing.Metadata   = new Dictionary<string, string?> { ["locale"] = "fr" };
            var mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<CustomPushSubscription>>();
            Assert.Equal(MutationResult.Applied, await mutation.UpdateAsync(existing, null));
        }

        using (var scope = host.Services.CreateScope()) {
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<CustomPushSubscription>>();
            var updated    = await repository.SingleOrDefaultAsync(
                query => query.Where(row => row.Owner == "owners/one" && row.ProviderKey == "primary"),
                default,
                new QueryOptions(IgnoreCache: true));
            Assert.NotNull(updated);
            Assert.Equal(versionBeforeDelete, updated.BindingVersion);
            Assert.Equal("fr", updated.Metadata!["locale"]);
        }

        using (var scope = host.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
            var added = Assert.IsType<CustomPushSubscription>(await manager.AddAsync("owners/two", "sms", "secondary"));
            var another = Assert.IsType<CustomPushSubscription>(await manager.AddAsync("owners/two", "sms", "another"));
            Assert.NotEqual(Guid.Empty, added.BindingVersion);
            Assert.NotEqual(Guid.Empty, another.BindingVersion);
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            var page = await dispatcher.SendAsync<GetPushSubscriptionsQuery, PushSubscriptionPage<SchemataPushSubscription>>(
                new("owners/two", "sms"));
            Assert.IsType<CustomPushSubscription>(Assert.Single(page.Subscriptions));
            Assert.NotNull(page.NextPageToken);
            Assert.NotEmpty(page.NextPageToken);

            var actual = new List<Guid>();
            await foreach (var subscription in manager.GetForOwnerAsync("owners/two", "sms")) {
                actual.Add(Assert.IsType<CustomPushSubscription>(subscription).Uid);
            }
            Assert.Equal(new[] { added.Uid, another.Uid }.Order(), actual.Order());
        }

        using (var scope = host.Services.CreateScope()) {
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<CustomPushSubscription>>();
            var row = await repository.SingleOrDefaultAsync(q => q.Where(x => x.CanonicalName == "customPushSubscriptions/custom-1"));
            Assert.NotNull(row);
            await dispatcher.SendAsync<RemovePushSubscriptionRequest, Unit>(new("owners/one", row.CanonicalName!, row.BindingVersion, row.Timestamp));
        }

        Guid retainedUid;
        using (var scope = host.Services.CreateScope()) {
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<CustomPushSubscription>>();
            {
                var retained = await repository.FirstOrDefaultAsync(
                    query => query.Where(row => row.Owner == "owners/one" && row.ProviderKey == "primary"),
                    default,
                    new QueryOptions(IgnoreSoftDelete: true));
                Assert.IsType<CustomPushSubscription>(retained);
                Assert.NotNull(retained!.DeleteTime);
                Assert.Equal(versionBeforeDelete, retained.BindingVersion);
                retainedUid = retained.Uid;
            }
        }

        using (var scope = host.Services.CreateScope()) {
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            var restored   = await dispatcher.SendAsync<AddPushSubscriptionRequest, SchemataPushSubscription?>(
                new("owners/one", "email", "primary", new Dictionary<string, string?> { ["locale"] = "ja" }));
            var customRestored = Assert.IsType<CustomPushSubscription>(restored);
            Assert.Equal(retainedUid, customRestored.Uid);
            Assert.NotEqual(Guid.Empty, customRestored.BindingVersion);
            Assert.NotEqual(versionBeforeDelete, customRestored.BindingVersion);
        }
    }

    [Fact]
    public async Task List_Pages_Only_Exact_Owner_And_Provider_Matches_On_Case_Insensitive_Storage() {
        const string owner = "owners/application";
        const string otherOwner = "owners/Application";
        await using var host = await Host.CreateAsync(linq: false, caseInsensitiveAddress: true, useOwner: true,
            configure: services => services.Configure<SchemataResourceOptions>(options => options.MaxPageSize = 3));
        await using (var db = await host.Services.GetRequiredService<IDbContextFactory<Database>>().CreateDbContextAsync()) {
            db.Subscriptions.AddRange(
                Row(1, otherOwner, "email", "foreign"),
                Row(2, owner, "email", "first"),
                Row(3, owner, "Email", "other-provider"),
                Row(4, owner, "email", "second"),
                Row(5, owner, "email", "retired", DateTime.UnixEpoch),
                Row(6, owner, "email", "third"),
                Row(7, otherOwner, "email", "foreign-last"));
            await db.SaveChangesAsync();
        }

        await using var scope = host.Services.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var first = await Page(new(owner, "email", 1));
        Assert.Equal("first", Assert.Single(first.Subscriptions).ProviderKey);
        Assert.NotNull(first.NextPageToken);

        var last = await Page(new(owner, "email", 2, first.NextPageToken));
        Assert.Equal(["second", "third"], last.Subscriptions.Select(row => row.ProviderKey));
        Assert.Null(last.NextPageToken);

        Assert.Equal("other-provider", Assert.Single((await Page(new(owner, "Email"))).Subscriptions).ProviderKey);
        Assert.Empty((await Page(new("owners/APPLICATION", "email"))).Subscriptions);
        await Assert.ThrowsAsync<InvalidArgumentException>(() => Page(new(otherOwner, "email", 1, first.NextPageToken)));
        await Assert.ThrowsAsync<InvalidArgumentException>(() => Page(new(owner, "Email", 1, first.NextPageToken)));

        var all = new List<string?>();
        var manager = scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
        await foreach (var row in manager.GetForOwnerAsync(owner)) all.Add(row.ProviderKey);
        Assert.Equal(["first", "other-provider", "second", "third"], all);

        Task<PushSubscriptionPage<SchemataPushSubscription>> Page(GetPushSubscriptionsQuery query) =>
            dispatcher.SendAsync<GetPushSubscriptionsQuery, PushSubscriptionPage<SchemataPushSubscription>>(query);

        static CustomPushSubscription Row(int id, string owner, string provider, string key, DateTime? retired = null) => new() {
            Uid           = new Guid(id, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
            Owner         = owner,
            Provider      = provider,
            ProviderKey   = key,
            Name          = key,
            CanonicalName = $"customPushSubscriptions/{key}",
            DeleteTime    = retired,
        };
    }

    [Table("CustomPushSubscriptions")]
    [CanonicalName("customPushSubscriptions/{custom_push_subscription}")]
    [Schemata.Abstractions.Entities.PrimaryKey(nameof(Uid))]
    [Index(nameof(Owner), nameof(Provider), nameof(ProviderKey), IsUnique = true)]
    [IndexAttribute(nameof(Owner), nameof(Provider), nameof(ProviderKey), IsUnique = true)]
    public sealed class CustomPushSubscription : SchemataPushSubscription;

    public sealed class Database(DbContextOptions<Database> options) : DbContext(options)
    {
        public DbSet<CustomPushSubscription> Subscriptions { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder model) {
            // The CLR base type is concrete; map the selected type as its own root so the unselected
            // built-in subscription does not join the model.
            model.Entity<CustomPushSubscription>().HasBaseType((Type?)null);
        }
    }

    private sealed class CaseInsensitiveAddressModel(ModelCustomizerDependencies dependencies) : ModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder model, DbContext context) {
            new SchemataModelCustomizer(Dependencies).Customize(model, context);
            var entity = model.Entity<CustomPushSubscription>();
            entity.Property(row => row.Owner).UseCollation("NOCASE");
            entity.Property(row => row.Provider).UseCollation("NOCASE");
            entity.Property(row => row.ProviderKey).UseCollation("NOCASE");
        }
    }

    public sealed class Connection(DataOptions options) : DataConnection(options);

    private sealed class CustomNameAdvisor(Func<string> nextName) : IRepositoryAddAdvisor<CustomPushSubscription>
    {
        public int Order => AdviceAddCanonicalName.DefaultOrder - 1_000_000;

        public Task<AdviseResult> AdviseAsync(
            AdviceContext                 ctx,
            IRepository<CustomPushSubscription> repository,
            CustomPushSubscription        entity,
            MutationOptions      options,
            CancellationToken             ct
        ) {
            entity.Name ??= nextName();
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    internal sealed class Host(IServiceCollection registrations, ServiceProvider services, string path) : IAsyncDisposable
    {
        public ServiceProvider Services => services;

        public ServiceProvider OpenInstance() => registrations.BuildServiceProvider();

        public static async Task<Host> CreateAsync(bool linq, Action<IServiceCollection>? configure = null, bool useOwner = false,
                                                   Action<SchemataPushBuilder>? providers = null, bool caseInsensitiveAddress = false) {
            var path     = Path.Combine(Path.GetTempPath(), $"schemata-custom-push-{Guid.NewGuid():N}.db");
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            services.Configure<SchemataResourceOptions>(options => {
                options.DefaultPageSize = 1;
                options.MaxPageSize = 1;
            });
            services.AddSingleton(TimeProvider.System);
            PushTestResources.AddResourceTypeResolver(services, typeof(CustomPushSubscription));
            services.AddSingleton<IRepositoryAddAdvisor<CustomPushSubscription>>(
                new CustomNameAdvisor(new NameSequence().Next));

            configure?.Invoke(services);

            if (linq) {
                var mapping = new MappingSchema();
                mapping.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());
                var options = new DataOptions().UseSQLite($"Data Source={path};Pooling=False").UseMappingSchema(mapping);
                services.AddSingleton<Func<Connection>>(_ => () => new(options));
                var repository = services.AddRepository<CustomPushSubscription, LinqToDbRepository<Connection, CustomPushSubscription>>();
                if (useOwner) repository.UseOwner();
                services.AddScoped<IUnitOfWork<Connection>, LinqToDbUnitOfWork<Connection>>();

                var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
                var push = builder.UsePush<CustomPushSubscription>();
                providers?.Invoke(push);
                builder.Invoke(services);

                using var connection = new Connection(options);
                connection.CreateTable<CustomPushSubscription>(tableOptions: TableOptions.CreateIfNotExists);
                connection.Execute(
                    "CREATE UNIQUE INDEX IF NOT EXISTS \"IX_CustomPushSubscriptions_Owner_Provider_ProviderKey\" "
                  + "ON \"CustomPushSubscriptions\" (\"Owner\", \"Provider\", \"ProviderKey\")");
            } else {
                services.AddDbContextFactory<Database>(options => {
                    options.UseSqlite($"Data Source={path};Pooling=False");
                    if (caseInsensitiveAddress) options.ReplaceService<IModelCustomizer, CaseInsensitiveAddressModel>();
                    else options.ReplaceService<IModelCustomizer, SchemataModelCustomizer>();
                });
                var repository = services.AddRepository<CustomPushSubscription, EfCoreRepository<Database, CustomPushSubscription>>();
                if (useOwner) repository.UseOwner();
                services.AddScoped<IUnitOfWork<Database>, EfCoreUnitOfWork<Database>>();

                var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
                var push = builder.UsePush<CustomPushSubscription>();
                providers?.Invoke(push);
                builder.Invoke(services);
            }

            var root = services.BuildServiceProvider();
            if (!linq) {
                await using var database = await root.GetRequiredService<IDbContextFactory<Database>>().CreateDbContextAsync();
                await database.Database.EnsureCreatedAsync();
            }

            return new(services, root, path);
        }

        public async ValueTask DisposeAsync() {
            await services.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) {
                File.Delete(path);
            }
        }
    }

    private sealed class NameSequence
    {
        private int _names;

        public string Next() => $"custom-{++_names}";
    }
}
