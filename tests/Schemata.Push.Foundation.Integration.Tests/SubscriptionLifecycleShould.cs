using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;
using Xunit;

namespace Schemata.Push.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class SubscriptionLifecycleShould
{
    private const string Owner   = "owners/application";
    private const string Browser = "webpush";
    private const string Address = "https://push.example.test/send/private-subscription-token";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Keeps_Browsers_And_Application_Receivers_Independent_Across_Scopes(bool linq) {
        await using var host = await CustomPushSubscriptionShould.Host.CreateAsync(linq, Configure, providers: push => {
            push.AddStandardWebhooks();
            push.AddCloudEvents().UseHttp();
        });
        var firefox = new Dictionary<string, string?> { ["webpush.browser"] = "Mozilla" };
        var edge    = new Dictionary<string, string?> { ["webpush.browser"] = "MsEdge" };
        var first   = new PushSubscriptionRegistration(new(Address, new() { ["auth"] = "secret-one" }));
        var second  = new PushSubscriptionRegistration(new("https://push.example.test/send/private-edge-token"),
                                                       ["ops", "ops-2", "Ops", "ops"], ["ops"]);
        SchemataPushSubscription firefoxRow;
        SchemataPushSubscription edgeRow;
        await using (var scope = host.Services.CreateAsyncScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
            firefoxRow = Assert.IsAssignableFrom<SchemataPushSubscription>(
                await manager.AddAsync("users/one", Browser, "firefox", firefox, registration: first));
            edgeRow = Assert.IsAssignableFrom<SchemataPushSubscription>(
                await manager.AddAsync("users/one", Browser, "edge", edge, registration: second));
            await manager.AddAsync(Owner, "standard-webhooks", "partner",
                registration: new(new("https://partner.example.test/webhook/private")));
            await manager.AddAsync(Owner, "cloudevents", "partner", new() { ["cloudevents.binding"] = "http" },
                registration: new(new("https://partner.example.test/events/private")));
        }

        await using var receivingInstance = host.OpenInstance();
        await using (var scope = receivingInstance.CreateAsyncScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
            var repeat = Assert.IsAssignableFrom<SchemataPushSubscription>(await manager.AddAsync("users/one", Browser, "edge", edge,
                registration: second with { Channels = ["Ops", "ops", "ops-2"] }));
            Assert.Equal(edgeRow.BindingVersion, repeat.BindingVersion);
            Assert.Equal(edgeRow.Timestamp, repeat.Timestamp);
            await Assert.ThrowsAsync<AlreadyExistsException>(() => manager.AddAsync("users/one", Browser, "edge", edge,
                registration: second with { Channels = ["replacement"] }).AsTask());
            await Assert.ThrowsAsync<AlreadyExistsException>(() => manager.AddAsync("users/one", Browser, "firefox", firefox,
                registration: first with { Binding = new("https://push.example.test/new") }).AsTask());

            var rows = await ListAsync(manager, "users/one");
            var storedFirefox = Assert.Single(rows, x => x.Uid == firefoxRow.Uid);
            var storedEdge    = Assert.Single(rows, x => x.Uid == edgeRow.Uid);
            Assert.Empty(storedFirefox.Channels);
            Assert.Empty(storedFirefox.Topics);
            Assert.Equal(["ops", "ops-2", "Ops"], storedEdge.Channels);
            Assert.Equal(["ops"], storedEdge.Topics);
            Assert.NotNull(storedFirefox.ProtectedBinding);
            Assert.DoesNotContain(Address, storedFirefox.ProtectedBinding);
            Assert.DoesNotContain("secret-one", storedFirefox.ProtectedBinding);
            var json = JsonSerializer.Serialize(PushSubscriptionInfo.From(storedFirefox));
            Assert.DoesNotContain(Address, json);
            Assert.DoesNotContain("secret-one", json);
            Assert.DoesNotContain(storedFirefox.ProtectedBinding, json);
            Assert.Equal(["cloudevents", "standard-webhooks"], (await ListAsync(manager, Owner)).Select(x => x.Provider).Order());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rebuilds_Authorized_Owner_Scope_And_Rejects_Stale_Rotation(bool linq) {
        await using var host = await CustomPushSubscriptionShould.Host.CreateAsync(linq, Configure, useOwner: true);
        var material = new PushBindingMaterial(Address, new() { ["auth"] = "first-key" });
        var revised = material with { Credentials = new() { ["auth"] = "second-key" } };
        var guest = new ClaimsPrincipal(new ClaimsIdentity([new("sub", "users/guest")], "test"));
        var delegated = new ClaimsPrincipal(new ClaimsIdentity([new("sub", "users/operator"), new("delegated", Owner)], "test"));
        PushSubscriptionInfo view;
        await using (var scope = host.Services.CreateAsyncScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
            var row = Assert.IsAssignableFrom<SchemataPushSubscription>(await manager.AddAsync(Owner, Browser, "browser",
                registration: new(material, ["ops"], ["news"])));
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            var hidden = await dispatcher.SendAsync<ListPushControlRequest, PushSubscriptionPage<PushSubscriptionInfo>>(new(guest));
            Assert.Empty(hidden.Subscriptions);
            await dispatcher.SendAsync<DeletePushControlRequest, Unit>(new(guest, row.CanonicalName, row.BindingVersion, row.Timestamp));
            var visible = await dispatcher.SendAsync<ListPushControlRequest, PushSubscriptionPage<PushSubscriptionInfo>>(new(delegated));
            view = Assert.Single(visible.Subscriptions);
            Assert.Equal(row.Uid, view.Uid);
            Assert.Equal(["ops"], view.Channels);
        }

        await using (var scope = host.Services.CreateAsyncScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
            var reference = Assert.IsType<string>(view.CanonicalName);
            await Assert.ThrowsAsync<NotFoundException>(() => manager.RotateAsync("users/guest", reference,
                view.BindingVersion, view.Timestamp, revised).AsTask());
            var rotated = await manager.RotateAsync(Owner, reference, view.BindingVersion, view.Timestamp, revised);
            Assert.Equal(view.BindingVersion, rotated.BindingVersion);
            Assert.NotEqual(view.Timestamp, rotated.Timestamp);
            var updated = await manager.UpdateStateAsync(Owner, reference, rotated.BindingVersion, rotated.Timestamp, "confirmed-challenge");
            Assert.Equal(view.BindingVersion, updated.BindingVersion);
            Assert.NotEqual(rotated.Timestamp, updated.Timestamp);
            await Assert.ThrowsAsync<AbortedException>(() => manager.UpdateStateAsync(Owner, reference,
                rotated.BindingVersion, rotated.Timestamp, "stale-callback").AsTask());
            await Assert.ThrowsAsync<AbortedException>(() => manager.RotateAsync(Owner, reference,
                view.BindingVersion, view.Timestamp, material).AsTask());
            var persisted = Assert.Single(await ListAsync(manager, Owner));
            Assert.NotNull(persisted.ProtectedState);
            Assert.DoesNotContain("confirmed-challenge", persisted.ProtectedState);
            Assert.DoesNotContain(persisted.ProtectedState, JsonSerializer.Serialize(updated));
            await Assert.ThrowsAsync<AlreadyExistsException>(() => manager.AddAsync(Owner, Browser, "browser",
                registration: new(material, ["ops"], ["news"])).AsTask());
            Assert.NotNull(await manager.AddAsync(Owner, Browser, "browser", registration: new(revised, ["ops"], ["news"])));
        }

        await using (var scope = host.Services.CreateAsyncScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            var current = Assert.Single(await ListAsync(manager, Owner));
            await dispatcher.SendAsync<DeletePushControlRequest, Unit>(
                new(delegated, current.CanonicalName, current.BindingVersion, current.Timestamp));
            var restored = Assert.IsAssignableFrom<SchemataPushSubscription>(await manager.AddAsync(Owner, Browser, "browser",
                registration: new(revised)));
            Assert.Equal(view.Uid, restored.Uid);
            Assert.NotEqual(view.BindingVersion, restored.BindingVersion);
            Assert.Empty(restored.Channels);
            Assert.Empty(restored.Topics);
            Assert.Null(restored.ProtectedState);
            await Assert.ThrowsAsync<AbortedException>(() => manager.UpdateStateAsync(Owner, view.CanonicalName!,
                view.BindingVersion, restored.Timestamp, "stale-callback").AsTask());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejects_An_Over_Limit_Set_Without_Truncating_Or_Creating_A_Row(bool linq) {
        await using var host = await CustomPushSubscriptionShould.Host.CreateAsync(linq, services => {
            Configure(services);
            services.Configure<PushSubscriptionOptions>(o => {
                o.MaxIdentifierLength = 4;
                o.MaxMembers = 2;
            });
        });
        await using var scope = host.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
        var binding = new PushBindingMaterial(Address);
        await Assert.ThrowsAsync<InvalidArgumentException>(() => manager.AddAsync(Owner, Browser, "length",
            registration: new(binding, ["abcde"])).AsTask());
        await Assert.ThrowsAsync<InvalidArgumentException>(() => manager.AddAsync(Owner, Browser, "count",
            registration: new(binding, ["a", "b", "c"])).AsTask());
        await manager.AddAsync(Owner, Browser, "allowed", registration: new(binding, ["界界界界", "abc"]));
        var stored = Assert.Single(await ListAsync(manager, Owner));
        Assert.Equal(["界界界界", "abc"], stored.Channels);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rebinds_The_Same_Reference_With_A_Fresh_Version_And_No_Inherited_Memberships(bool linq) {
        await using var host = await CustomPushSubscriptionShould.Host.CreateAsync(linq, Configure);
        await using var scope = host.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
        var original = Assert.IsAssignableFrom<SchemataPushSubscription>(await manager.AddAsync(Owner, Browser, "device",
            new() { ["webpush.browser"] = "Mozilla" }, registration: new(new(Address), ["old"], ["old"])));
        var previous = new PushEndpoint(Browser, original.CanonicalName!, original.BindingVersion);
        var replacement = new PushSubscriptionRegistration(new("https://push.example.test/send/new-endpoint"), ["new"]);
        await Assert.ThrowsAsync<InvalidArgumentException>(() => manager.RebindAsync(
            Owner, previous.Reference, previous.Version, original.Timestamp, replacement,
            new() { ["webpush.browser"] = new string('x', 129) }).AsTask());

        var rebound = await manager.RebindAsync(Owner, previous.Reference, previous.Version, original.Timestamp,
            replacement, new() { ["webpush.browser"] = "MsEdge" });
        Assert.Equal(previous.Reference, rebound.CanonicalName);
        Assert.NotEqual(previous.Version, rebound.BindingVersion);
        Assert.Equal(["new"], rebound.Channels);
        Assert.Empty(rebound.Topics);
        var targets = scope.ServiceProvider.GetRequiredService<ISubscriptionTargets>();
        Assert.Null(await targets.FindAsync(previous));
        var current = Assert.IsAssignableFrom<SchemataPushSubscription>(
            await targets.FindAsync(previous with { Version = rebound.BindingVersion }));
        Assert.Equal(original.Uid, current.Uid);
        Assert.Equal("MsEdge", Assert.Single(current.Metadata!).Value);
        Assert.DoesNotContain("MsEdge", JsonSerializer.Serialize(rebound));

        var cleared = await manager.RebindAsync(Owner, previous.Reference, rebound.BindingVersion, rebound.Timestamp,
            new(new(Address)));
        var afterClear = Assert.IsAssignableFrom<SchemataPushSubscription>(
            await targets.FindAsync(previous with { Version = cleared.BindingVersion }));
        Assert.Equal(cleared.BindingVersion, afterClear.BindingVersion);
        Assert.Null(afterClear.Metadata);
    }

    [Theory]
    [InlineData("owners/Application", Browser, "device", false)]
    [InlineData(Owner, "Webpush", "device", false)]
    [InlineData(Owner, Browser, "Device", false)]
    [InlineData("owners/Application", Browser, "device", true)]
    [InlineData(Owner, "Webpush", "device", true)]
    [InlineData(Owner, Browser, "Device", true)]
    public async Task Rejects_A_Collation_Only_Registration_Without_Changing_The_Old_Binding(
        string owner, string provider, string key, bool retired
    ) {
        await using var host = await CustomPushSubscriptionShould.Host.CreateAsync(linq: false, useOwner: true,
            caseInsensitiveAddress: true, configure: ConfigureCaseVariants);
        await using var scope = host.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
        var original = new PushSubscriptionRegistration(new(Address), ["ops"], ["news"]);
        var created = Assert.IsType<CustomPushSubscriptionShould.CustomPushSubscription>(
            await manager.AddAsync(Owner, Browser, "device", registration: original));
        if (retired) {
            await manager.RemoveAsync(Owner, Assert.IsType<string>(created.CanonicalName), created.BindingVersion, created.Timestamp);
        }

        var before = await ReadOnlyRow();
        var replacement = new PushSubscriptionRegistration(new("https://push.example.test/replacement"), ["other"], ["alerts"]);
        await Assert.ThrowsAsync<AlreadyExistsException>(() =>
            manager.AddAsync(owner, provider, key, registration: retired ? replacement : original).AsTask());

        var after = await ReadOnlyRow();
        Assert.Equal((before.Uid, Owner, Browser, "device"), (after.Uid, after.Owner, after.Provider, after.ProviderKey));
        Assert.Equal((before.BindingVersion, before.Timestamp, before.DeleteTime, before.PurgeTime),
            (after.BindingVersion, after.Timestamp, after.DeleteTime, after.PurgeTime));
        Assert.Equal(Assert.IsType<string>(before.ProtectedBinding), after.ProtectedBinding);
        Assert.Equal(["ops"], after.Channels);
        Assert.Equal(["news"], after.Topics);

        var exact = Assert.IsType<CustomPushSubscriptionShould.CustomPushSubscription>(
            await manager.AddAsync(Owner, Browser, "device", registration: retired ? replacement : original));
        Assert.Equal(created.Uid, exact.Uid);
        if (retired) {
            Assert.NotEqual(before.BindingVersion, exact.BindingVersion);
            Assert.Null(exact.DeleteTime);
            Assert.Equal(["other"], exact.Channels);
            Assert.Equal(["alerts"], exact.Topics);
        } else {
            Assert.Equal((before.BindingVersion, before.Timestamp), (exact.BindingVersion, exact.Timestamp));
        }

        async Task<CustomPushSubscriptionShould.CustomPushSubscription> ReadOnlyRow() {
            var factory = host.Services.GetRequiredService<IDbContextFactory<CustomPushSubscriptionShould.Database>>();
            await using var db = await factory.CreateDbContextAsync();
            return await db.Subscriptions.AsNoTracking().SingleAsync();
        }
    }

    [Fact]
    public async Task Case_Distinct_Registration_Creates_An_Independent_Binding_When_Storage_Allows_It() {
        const string otherOwner = "owners/Application";
        await using var host = await CustomPushSubscriptionShould.Host.CreateAsync(linq: false, ConfigureCaseVariants, useOwner: true);
        await using var scope = host.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();

        var first = Assert.IsType<CustomPushSubscriptionShould.CustomPushSubscription>(
            await manager.AddAsync(Owner, Browser, "device", registration: new(new(Address), ["ops"])));
        var other = Assert.IsType<CustomPushSubscriptionShould.CustomPushSubscription>(
            await manager.AddAsync(otherOwner, Browser, "device", registration: new(new(Address + "-other"), ["alerts"])));

        Assert.NotEqual(first.Uid, other.Uid);
        var listed = Assert.Single(await ListAsync(manager, Owner));
        var listedOther = Assert.Single(await ListAsync(manager, otherOwner));
        Assert.Equal((first.Uid, Owner), (listed.Uid, listed.Owner));
        Assert.Equal((other.Uid, otherOwner), (listedOther.Uid, listedOther.Owner));
        Assert.Equal(["ops"], listed.Channels);
        Assert.Equal(["alerts"], listedOther.Channels);
    }

    private static void ConfigureCaseVariants(IServiceCollection services) {
        Configure(services);
        services.AddKeyedScoped<IPushRegistrationValidator>("Webpush", (_, _) => Mock.Of<IPushRegistrationValidator>());
    }

    [Fact]
    public void Managed_Enrollment_Uses_An_Owner_Bound_Protected_Dispatch_Payload() {
        const string endpoint = "https://push.example.test/private-binding";
        const string auth = "private-auth-value";
        var services = new ServiceCollection();
        services.AddSchemataPush();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var codec = scope.ServiceProvider.GetRequiredService<IRequestCodec<AddPushSubscriptionRequest, SchemataPushSubscription?>>();
        var message = new AddPushSubscriptionRequest(Owner, Browser, "browser",
            Registration: new(new(endpoint, new() { ["auth"] = auth }), ["ops"], ["news"]));

        var wire = codec.EncodeRequest(message);
        Assert.DoesNotContain(endpoint, wire.GetRawText());
        Assert.DoesNotContain(auth, wire.GetRawText());

        var decoded = codec.DecodeRequest(wire, null);
        var enrollment = Assert.IsType<PushSubscriptionRegistration>(decoded.Registration);
        Assert.Equal(endpoint, enrollment.Binding.Address);
        Assert.Equal(auth, enrollment.Binding.Credentials!["auth"]);
        Assert.Equal(["ops"], Assert.IsType<string[]>(enrollment.Channels));
        Assert.Equal(["news"], Assert.IsType<string[]>(enrollment.Topics));

        var swapped = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(wire)!;
        var ownerField = Assert.Single(swapped.Keys, key => key.Equals("owner", StringComparison.OrdinalIgnoreCase));
        swapped[ownerField] = JsonSerializer.SerializeToElement("owners/other");
        Assert.ThrowsAny<CryptographicException>(() => codec.DecodeRequest(JsonSerializer.SerializeToElement(swapped), null));
    }

    private static async Task<List<SchemataPushSubscription>> ListAsync(IPushSubscriptionManager manager, string owner) {
        var subscriptions = new List<SchemataPushSubscription>();
        await foreach (var subscription in manager.GetForOwnerAsync(owner)) {
            subscriptions.Add(subscription);
        }

        return subscriptions;
    }

    private static void Configure(IServiceCollection services) {
        services.AddKeyedScoped<IPushRegistrationValidator>(Browser, (_, _) => Mock.Of<IPushRegistrationValidator>());
        services.AddScoped<IPushOwnerResolver, DelegatedOwner>();
        services.AddSingleton(Mock.Of<IPushSubscriptionMembershipPolicy>());
    }

    private sealed class DelegatedOwner : IPushOwnerResolver
    {
        public string? Resolve(ClaimsPrincipal? principal) => principal?.FindFirst("delegated")?.Value
            ?? principal?.FindFirst("sub")?.Value;
    }
}
