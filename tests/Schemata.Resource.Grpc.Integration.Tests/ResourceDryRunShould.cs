using System;
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProtoBuf.Grpc.Client;
using Schemata.Abstractions.Resource;
using Schemata.Resource.Grpc.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Resource.Grpc.Integration.Tests;

[Collection("GrpcIntegration")]
[Trait("Layer", "Integration")]
[Trait("Category", "Integration")]
public class ResourceDryRunShould(WebAppFactory factory)
{
    [Fact]
    public async Task Create_ValidateOnly_Returns_Preview_And_Persists_Nothing() {
        var (channel, clientFactory) = factory.CreateGrpcChannelWithClient();
        using var ownedChannel = channel;
        var client = channel.CreateGrpcService<IResourceService<Student, Student, Student, Student>>(clientFactory);
        var fullName = $"GrpcDryRun{Guid.NewGuid():N}";

        var result = await client.CreateAsync(new() { FullName = fullName, ValidateOnly = true });

        Assert.NotNull(result);
        Assert.Equal(fullName, result.FullName);
        Assert.Equal(Guid.Empty, result.Uid);
        Assert.Null(result.EntityTag);
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<TestDbContext>>()
                                          .CreateDbContextAsync();
        Assert.False(await db.Students.AnyAsync(row => row.FullName == fullName));
    }

    [Fact]
    public async Task Update_ValidateOnly_Uses_Live_Mask_And_Freshness_Without_Saving() {
        var (channel, clientFactory) = factory.CreateGrpcChannelWithClient();
        using var ownedChannel = channel;
        var client = channel.CreateGrpcService<IResourceService<Student, Student, Student, Student>>(clientFactory);
        var created = await client.CreateAsync(new() { FullName = "stored", Grade = 3 });
        var name = Assert.IsType<Student>(created).CanonicalName;
        var read = await client.GetAsync(new GetRequest { CanonicalName = name });

        var stale = await Assert.ThrowsAsync<RpcException>(async () => await client.UpdateAsync(
            new() { CanonicalName = name, ValidateOnly = true, EntityTag = "\"stale\"" }));
        Assert.Equal(StatusCode.Aborted, stale.StatusCode);
        var invalid = await Assert.ThrowsAsync<RpcException>(async () => await client.UpdateAsync(
            new() { CanonicalName = name, ValidateOnly = true, UpdateMask = "invalid_field" }));
        Assert.Equal(StatusCode.InvalidArgument, invalid.StatusCode);

        var preview = await client.UpdateAsync(new() {
            CanonicalName = name, ValidateOnly = true, FullName = "preview", Grade = 99,
            UpdateMask = "full_name", EntityTag = read.EntityTag,
        });
        Assert.Equal("preview", preview?.FullName);
        Assert.Equal(3, preview?.Grade);
        Assert.Null(preview?.EntityTag);
        var stored = await client.GetAsync(new GetRequest { CanonicalName = name });
        Assert.Equal("stored", stored.FullName);
        Assert.Equal(read.EntityTag, stored.EntityTag);
    }
}
