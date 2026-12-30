using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Security.Foundation.Stores;
using Schemata.Security.Skeleton.Entities;
using Xunit;

namespace Schemata.Security.Foundation.Integration.Tests;

public sealed class CacheTokenStoreIntegrationShould
{
    [Fact]
    public async Task An_Omitted_Candidate_Mints_And_Stores_A_Value() {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new Mock<TimeProvider>();
        clock.Setup(t => t.GetUtcNow()).Returns(now);
        await using var host = new ServiceCollection()
            .AddSingleton(clock.Object)
            .AddMemoryCacheProvider()
            .AddScoped<CacheTokenStore<SchemataToken>>()
            .BuildServiceProvider();

        await using var issuance = host.CreateAsyncScope();
        var issuer = issuance.ServiceProvider.GetRequiredService<CacheTokenStore<SchemataToken>>();
        var issued = await issuer.GetOrCreateAsync(null, "dpop", "as:client-1", null, TimeSpan.FromMinutes(5));
        Assert.Matches("^[0-9A-F]{64}$", issued.Value);

        await using var reading = host.CreateAsyncScope();
        var reader = reading.ServiceProvider.GetRequiredService<CacheTokenStore<SchemataToken>>();
        var stored = await reader.GetAsync(null, "dpop", "as:client-1");
        Assert.NotNull(stored);
        Assert.Equal(issued.Value, stored.Value);
        Assert.Equal(now.UtcDateTime.AddMinutes(5), stored.ExpireTime);
    }
}
