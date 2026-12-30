using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProtoBuf.Grpc.Client;
using Schemata.Entity.Repository.Advisors;
using Schemata.Resource.Grpc.Integration.Tests.Fixtures;
using Schemata.Resource.Integration.Tests.Fixtures;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Tests.ResourceTransport;
using Xunit;

namespace Schemata.Resource.Grpc.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class AddressedUpdateShould
{
    [Fact]
    public async Task Create_On_Missing_Commits_Only_The_Addressed_Leaf_And_Parent() {
        const string target = "parents/allowed/records/requested";
        using var baseline = new WebAppFactory();
        using var host = baseline.WithWebHostBuilder(builder => {
            builder.UseSetting("ParentPreview", "true");
            builder.ConfigureTestServices(services => {
                services.AddSingleton<IResourceCreateAdvisor<ParentedRecord, ParentedRecordRequest, ParentedRecord>, UseAddressedName>();
                services.AddSingleton<IRepositoryAddAdvisor<ParentedRecord>, AddressedAdmission>();
            });
        });
        using var http = host.CreateClient(new() { BaseAddress = new("http://localhost") });
        using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        var client = channel.CreateGrpcService<IResourceService<ParentedRecord, ParentedRecordRequest, ParentedRecord, ParentedRecord>>(
            ResourceTestClients.Create(host.Services));
        async Task<ParentedRecord?> Update(string? note, string mask = "ignored_on_missing") => await client.UpdateAsync(new() {
            CanonicalName = target, Parent = "parents/untrusted", Note = note, AllowMissing = true, UpdateMask = mask,
        });
        foreach (var input in new[] { "other-leaf", "other-parent", null }) {
            var error = await Assert.ThrowsAsync<RpcException>(() => Update(input));
            Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
        }
        Assert.Null((await Update("skip"))?.CanonicalName);
        var created = Assert.IsType<ParentedRecord>(await Update("created"));
        Assert.Equal(target, created.CanonicalName);
        Assert.Equal("allowed", created.ParentId);
        Assert.Equal("created", (await client.GetAsync(new() { CanonicalName = target })).Note);
        Assert.Equal("updated", (await Update("updated", "note"))?.Note);

        await using var db = await host.Services.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync();
        var persisted = Assert.Single(await db.ParentedRecords.ToListAsync());
        Assert.Equal((target, "requested", "allowed", "updated"),
            (persisted.CanonicalName, persisted.Name, persisted.ParentId, persisted.Note));
    }
}
