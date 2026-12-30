using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Security.Foundation.Extensions;
using Schemata.Security.Foundation.Stores;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Security.Skeleton.SecurityConstants;

namespace Schemata.Security.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class TokenRoleSelectionShould
{
    [Fact]
    public async Task Default_Security_Stores_A_Nonce_And_Rejects_An_Unknown_Role() {
        var builder = WebApplication.CreateBuilder();
        builder.UseSchemata(schema => schema.UseSecurity());
        builder.Services.AddMemoryCacheProvider();
        await using var host = builder.Services.BuildServiceProvider();
        await using (var scope = host.CreateAsyncScope()) {
            var store = scope.ServiceProvider.GetRequiredKeyedService<ITokenStore<SchemataToken>>(TokenTypes.Nonce);
            var issued = await store.GetOrCreateAsync(null, TokenTypes.Nonce, "request", "issued", TimeSpan.FromMinutes(5));
            Assert.Equal("issued", issued.Value);
        }
        await using var reader = host.CreateAsyncScope();
        var slots = reader.ServiceProvider.GetRequiredKeyedService<ITokenStore<SchemataToken>>(TokenTypes.Nonce);
        var reused = await slots.GetOrCreateAsync(null, TokenTypes.Nonce, "request", "candidate", TimeSpan.FromMinutes(5));
        Assert.Equal("issued", reused.Value);
        Assert.Throws<InvalidOperationException>(() =>
            reader.ServiceProvider.GetRequiredKeyedService<ITokenStore<SchemataToken>>("unknown"));
    }

    [Theory]
    [InlineData(TokenTypes.Nonce, false)]
    [InlineData(TokenTypes.Nonce, true)]
    [InlineData(TokenTypes.Jti, false)]
    [InlineData(TokenTypes.Jti, true)]
    [InlineData(TokenTypes.RateSlot, false)]
    [InlineData(TokenTypes.RateSlot, true)]
    public async Task Issue_And_Reuse_The_Slot_Only_In_The_Host_Selected_Store(string role, bool registerLast) {
        await using var replacement = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddMemoryCacheProvider()
            .AddScoped<CacheTokenStore<SchemataToken>>()
            .BuildServiceProvider();
        await using var replacementScope = replacement.CreateAsyncScope();
        var selected = replacementScope.ServiceProvider.GetRequiredService<CacheTokenStore<SchemataToken>>();
        var services = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddMemoryCacheProvider();
        if (!registerLast) {
            services.AddKeyedScoped<ITokenStore<SchemataToken>>(role, (_, _) => selected);
        }
        services.AddTokenStores<SchemataToken>();
        if (registerLast) {
            services.AddKeyedScoped<ITokenStore<SchemataToken>>(role, (_, _) => selected);
        }
        await using var host = services.BuildServiceProvider();
        var ttl = TimeSpan.FromMinutes(5);

        await using (var issuance = host.CreateAsyncScope()) {
            var slots = issuance.ServiceProvider.GetRequiredKeyedService<ITokenStore<SchemataToken>>(role);
            var issued = await slots.GetOrCreateAsync(null, role, "request", "issued", ttl);
            Assert.Equal("issued", issued.Value);
        }
        await using (var replay = host.CreateAsyncScope()) {
            var slots = replay.ServiceProvider.GetRequiredKeyedService<ITokenStore<SchemataToken>>(role);
            var reused = await slots.GetOrCreateAsync(null, role, "request", "replay", ttl);
            Assert.Equal("issued", reused.Value);
            Assert.Null(await replay.ServiceProvider.GetRequiredService<CacheTokenStore<SchemataToken>>()
                .GetAsync(null, role, "request"));
        }
        await using var reader = replacement.CreateAsyncScope();
        Assert.Equal("issued", (await reader.ServiceProvider.GetRequiredService<CacheTokenStore<SchemataToken>>()
            .GetAsync(null, role, "request"))?.Value);
    }
}
