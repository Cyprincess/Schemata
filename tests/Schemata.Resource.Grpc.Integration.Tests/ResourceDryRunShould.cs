using System;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProtoBuf.Grpc.Client;
using Schemata.Abstractions.Resource;
using Schemata.Resource.Grpc.Integration.Tests.Fixtures;
using Schemata.Resource.Integration.Tests.Fixtures;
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

        var created = Assert.IsType<Student>(await client.CreateAsync(new() { FullName = fullName }));
        Assert.Equal(result.FullName, created.FullName);
        Assert.NotEqual(Guid.Empty, created.Uid);
        Assert.True(await db.Students.AnyAsync(row => row.Uid == created.Uid));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_Without_A_Detail_Uses_The_Empty_Wire_Result_For_Live_And_Preview(bool validateOnly) {
        var (channel, clientFactory) = factory.CreateGrpcChannelWithClient();
        using var ownedChannel = channel;
        var client = channel.CreateGrpcService<IResourceService<Trash, Trash, Trash, Trash>>(clientFactory);

        var result = Assert.IsType<Trash>(await client.CreateAsync(new() { FullName = "NoWrite", ValidateOnly = validateOnly }));

        Assert.Null(result.CanonicalName);
        Assert.Null(result.FullName);
        Assert.Equal(Guid.Empty, result.Uid);
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync();
        Assert.False(await db.Trashes.AnyAsync(row => row.FullName == "NoWrite"));
    }

    [Fact]
    public async Task Create_With_Separate_Dto_Authorizes_The_Message_Parent_In_Both_Modes() {
        using var host = factory.WithWebHostBuilder(builder => builder.UseSetting("ParentPreview", "true"));
        using var http = host.CreateClient(new() { BaseAddress = new("http://localhost") });
        using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        var client = channel.CreateGrpcService<IResourceService<ParentedRecord, ParentedRecordRequest, ParentedRecord, ParentedRecord>>(
            ResourceTestClients.Create(host.Services));

        foreach (var preview in new[] { false, true }) {
            var denied = await Assert.ThrowsAsync<RpcException>(async () =>
                await client.CreateAsync(new() { Parent = "parents/denied", ValidateOnly = preview }));
            Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);
        }

        var candidate = Assert.IsType<ParentedRecord>(await client.CreateAsync(new() {
            Parent = "parents/allowed", Note = "preview", ValidateOnly = true,
        }));
        Assert.Equal(("allowed", "preview"), (candidate.ParentId, candidate.Note));
        Assert.StartsWith("parents/allowed/records/", candidate.CanonicalName);

        await using var db = await host.Services.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync();
        Assert.Empty(await db.ParentedRecords.ToListAsync());
        var created = Assert.IsType<ParentedRecord>(await client.CreateAsync(new() { Parent = "parents/allowed" }));
        Assert.Equal("allowed", created.ParentId);
        var persisted = Assert.Single(await db.ParentedRecords.ToListAsync());
        Assert.Equal(("allowed", created.CanonicalName), (persisted.ParentId, persisted.CanonicalName));
        Assert.StartsWith("parents/allowed/records/", persisted.CanonicalName);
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
