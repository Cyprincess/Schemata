using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Tests;
using Schemata.Caching.Skeleton;
using Schemata.Entity.Repository;
using Schemata.Security.Foundation;
using Schemata.Security.Foundation.Stores;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Tests;

public sealed class JwksPublishedStoreRowShould
{
    private const string Issuer = "https://as.example";

    [Fact]
    public async Task Publish_The_Seeded_Row_Through_A_JwksHandler_Over_A_Real_SecurityStore() {
        var store   = NewStore();
        var options = Options.Create(new SchemataAuthorizationOptions { Issuer = Issuer });
        var row     = TestSecurityKeys.AddSigningRow(store, Issuer);
        var http    = new Mock<IHttpClientFactory>();
        http.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new());

        var result = await new JwksHandler<SchemataSecurity>(
            store,
            http.Object,
            new Mock<ICacheProvider>().Object,
            Options.Create(new SchemataSecurityOptions()),
            options).ExecuteAsync();
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Data));
        var keys   = json.RootElement.GetProperty("keys");

        Assert.Equal(1, keys.GetArrayLength());
        Assert.Equal(row.Kid, keys[0].GetProperty("kid").GetString());
        Assert.Equal(SigningAlgorithms.RsaSha256, keys[0].GetProperty("alg").GetString());
    }

    private static SecurityStore<SchemataSecurity> NewStore() {
        var rows       = new List<SchemataSecurity>();
        var repository = new Mock<IRepository<SchemataSecurity>>();
        repository.Setup(r => r.AddAsync(It.IsAny<SchemataSecurity>(), It.IsAny<CancellationToken>(),
                                         It.IsAny<MutationOptions>()))
                  .Callback<SchemataSecurity, CancellationToken, MutationOptions>((row, _, _) => rows.Add(row))
                  .ReturnsAsync(MutationResult.Applied);
        repository.Setup(r => r.Begin()).Returns(() => new Mock<IUnitOfWork>().Object);
        repository.Setup(r => r.ListAsync(
                       It.IsAny<Func<IQueryable<SchemataSecurity>, IQueryable<SchemataSecurity>>>(),
                       It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns<Func<IQueryable<SchemataSecurity>, IQueryable<SchemataSecurity>>, CancellationToken, QueryOptions>(
                      (query, ct, _) => Enumerate(query(rows.AsQueryable()), ct));

        // The store shares the actual open-generic mutation owner with production; the real
        // template stages through the repository mock and self-commits its unit of work.
        var services = new ServiceCollection();
        services.AddSingleton(repository.Object);
        var provider = services.BuildServiceProvider();

        return new(new ResourceMutation<SchemataSecurity>(provider), provider);
    }

    private static async IAsyncEnumerable<SchemataSecurity> Enumerate(
        IEnumerable<SchemataSecurity> rows,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default
    ) {
        foreach (var row in rows) {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return row;
        }
    }
}
