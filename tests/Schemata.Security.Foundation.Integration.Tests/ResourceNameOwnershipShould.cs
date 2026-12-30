using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Security.Foundation.Stores;
using Schemata.Security.Skeleton.Entities;
using Xunit;

namespace Schemata.Security.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Integration")]
public class ResourceNameOwnershipShould
{
    [Fact]
    public async Task Persist_And_Deduplicate_Slots_By_Key_Independent_Of_Consumer_Name() {
        await using var host = await RepositoryTokenStoreIntegrationShould.VetoHost.CreateAsync(linq: false);
        using var scope = host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>();
        var first = await store.GetOrCreateAsync(null, "test-slots", "nonce", "first", TimeSpan.FromMinutes(5));
        var second = await store.GetOrCreateAsync(null, "test-slots", "nonce", "second", TimeSpan.FromMinutes(5));
        Assert.Equal(first.Uid, second.Uid);
        Assert.Equal("first", second.Value);
        Assert.Equal("nonce", second.Key);
        Assert.StartsWith("resource-", second.Name);
        Assert.NotEqual(second.Key, second.Name);
        Assert.Equal("tokens/" + second.Name, second.CanonicalName);
        var explicitName = await store.CreateAsync(new() { Name = "caller-supplied", Provider = "test-slots", Key = "explicit" });
        Assert.Equal("caller-supplied", explicitName!.Name);
        Assert.Equal("tokens/caller-supplied", explicitName.CanonicalName);
        await store.SetAsync(null, "test-slots", "nonce", "updated", null);
        Assert.Equal("updated", (await store.GetAsync(null, "test-slots", "nonce"))!.Value);
        await store.RemoveAsync(null, "test-slots", "nonce");
        Assert.Null(await store.GetAsync(null, "test-slots", "nonce"));
    }

    [Fact]
    public async Task Preserve_Caller_Name_While_Rejecting_Unnamed_Rows_Without_Consumer_Advisor() {
        await using var host = await RepositoryTokenStoreIntegrationShould.VetoHost.CreateAsync(linq: false, nameRows: false);
        using var scope = host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>();
        var named = await store.CreateAsync(new() { Name = "caller-token", Key = "caller-key", Provider = "test-slots" });
        Assert.Equal("caller-token", named!.Name);
        Assert.Equal("tokens/caller-token", named.CanonicalName);
        await Assert.ThrowsAsync<ValidationException>(() => store.CreateAsync(new() { Key = "unnamed-key" }));
        using var verify = host.Services.CreateScope();
        var repository = verify.ServiceProvider.GetRequiredService<IRepository<SchemataToken>>();
        Assert.Equal(0, await repository.CountAsync(tokens => tokens.Where(token => token.Key == "unnamed-key")));
    }
}
