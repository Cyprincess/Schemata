using System;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProtoBuf.Grpc.Client;
using Schemata.Resource.Grpc.Integration.Tests.Fixtures;
using Schemata.Resource.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Resource.Grpc.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ResourceParentBindingShould
{
    [Fact]
    public async Task List_Requires_An_Explicit_Supported_Parent() {
        const string record = "parents/allowed/records/one";
        const string sibling = "parents/sibling/records/two";
        using var baseline = new WebAppFactory();
        using var host = baseline.WithWebHostBuilder(builder => builder.UseSetting("ParentPreview", "true"));
        using var http = host.CreateClient(new() { BaseAddress = new("http://localhost") });
        using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        await using (var db = await host.Services.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync()) {
            db.ParentedRecords.AddRange(
                new() { Uid = Guid.NewGuid(), Name = "one", CanonicalName = record, ParentId = "allowed", Note = "initial" },
                new() { Uid = Guid.NewGuid(), Name = "two", CanonicalName = sibling, ParentId = "sibling", Note = "initial" });
            await db.SaveChangesAsync();
        }
        var client = channel.CreateGrpcService<IResourceService<ParentedRecord, ParentedRecordRequest, ParentedRecord, ParentedRecord>>(
            ResourceTestClients.Create(host.Services));

        foreach (var parent in new[] { null, "", " ", "parents/-", "wrong/allowed" }) {
            var error = await Assert.ThrowsAsync<RpcException>(() => client.ListAsync(new() { Parent = parent }).AsTask());
            Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
        }

        var allowed = await client.ListAsync(new() { Parent = "parents/allowed" });
        Assert.Equal(record, Assert.Single(allowed.Entities!).CanonicalName);
        var other = await client.ListAsync(new() { Parent = "parents/sibling" });
        Assert.Equal(sibling, Assert.Single(other.Entities!).CanonicalName);
    }
}
