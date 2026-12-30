using System;
using System.Net;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Core.Building;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Push.Http.Integration.Tests.Fixtures;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;
using Xunit;

namespace Schemata.Push.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class CustomPushHttpFeatureShould
{
    [Fact]
    public Task MapHttp_Creates_And_Lists_The_Selected_Subscription_Type() =>
        CreateAndListAsync<TransportSubscription>(custom: true, "transportSubscriptions/http-device");

    [Fact]
    public Task MapHttp_Creates_And_Lists_The_Default_Subscription_Type() =>
        CreateAndListAsync<SchemataPushSubscription>(custom: false, "pushSubscriptions/http-device");

    private static async Task CreateAndListAsync<TSubscription>(bool custom, string reference)
        where TSubscription : SchemataPushSubscription, new() {
        await using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.UseSchemata(schema => {
            schema.UseAuthentication(auth => auth.AddScheme<AuthenticationSchemeOptions, PushAuthenticationHandler>("Test", _ => { }),
                options => options.DefaultScheme = "Test", null);
            if (custom) schema.UsePush<TSubscription>().MapHttp();
            else schema.UsePush().MapHttp();
        });
        var services = builder.Services;
        services.AddDbContextFactory<SubscriptionDb<TSubscription>>(options =>
            options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<TSubscription, EfCoreRepository<SubscriptionDb<TSubscription>, TSubscription>>();
        services.AddScoped<IUnitOfWork<SubscriptionDb<TSubscription>>, EfCoreUnitOfWork<SubscriptionDb<TSubscription>>>();
        services.AddScoped<IRepositoryAddAdvisor<TSubscription>, NameSubscription<TSubscription>>();
        var resources = new ResourceRegistry();
        resources.Add(new(typeof(TestSubject)), []);
        resources.Add(new(typeof(TSubscription)), []);
        services.AddSingleton(resources);
        services.AddSingleton<IResourceTypeResolver, DefaultResourceTypeResolver>();
        services.AddKeyedSingleton<IPushSubscriptionControlPolicy>("fcm", new PersonalSubscriptionPolicy());

        await using var app = builder.Build();
        await using (var scope = app.Services.CreateAsyncScope()) {
            await scope.ServiceProvider.GetRequiredService<SubscriptionDb<TSubscription>>().Database.EnsureCreatedAsync();
        }
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Owner", "users/alice");
        using var response = await client.PostAsJsonAsync("/v1/push/subscriptions",
            new { provider = "fcm", provider_key = "private-device" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("private-device", body, StringComparison.Ordinal);
        var created = Assert.IsType<PushSubscriptionInfo>(System.Text.Json.JsonSerializer.Deserialize<PushSubscriptionInfo>(body, SchemataJson.Default));
        Assert.Equal(reference, created.CanonicalName);
        var page = Assert.IsType<PushSubscriptionPage<PushSubscriptionInfo>>(await client.GetFromJsonAsync<PushSubscriptionPage<PushSubscriptionInfo>>(
            "/v1/push/subscriptions?provider=fcm", SchemataJson.Default));
        var listed = Assert.Single(page.Subscriptions);
        Assert.Equal((created.Uid, reference, "fcm"), (listed.Uid, listed.CanonicalName, listed.Provider));
    }

    [CanonicalName("transportSubscriptions/{transport_subscription}")]
    private sealed class TransportSubscription : SchemataPushSubscription
    {
        public TransportSubscription() { }
    }

    private sealed class SubscriptionDb<TSubscription>(DbContextOptions<SubscriptionDb<TSubscription>> options) : DbContext(options)
        where TSubscription : SchemataPushSubscription
    {
        public DbSet<TSubscription> Subscriptions => Set<TSubscription>();
    }

    private sealed class NameSubscription<TSubscription> : IRepositoryAddAdvisor<TSubscription>
        where TSubscription : SchemataPushSubscription
    {
        public int Order => int.MinValue;

        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<TSubscription> repository,
            TSubscription entity, MutationOptions options, CancellationToken ct = default) {
            entity.Name = "http-device";
            return Task.FromResult(AdviseResult.Continue);
        }
    }
}
