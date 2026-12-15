using System;
using System.Threading.Tasks;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ProtoBuf.Grpc;
using ProtoBuf.Grpc.Configuration;
using Schemata.Abstractions.Resource;
using Schemata.Core.Building;
using ProtoBuf.Grpc.Client;
using Schemata.Resource.Grpc.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Resource.Grpc.Integration.Tests;

[Collection("GrpcIntegration")]
[Trait("Category", "Integration")]
public class ResourceGrpcIntegrationShould
{
    private readonly WebAppFactory _factory;

    public ResourceGrpcIntegrationShould(WebAppFactory factory) { _factory = factory; }

    [Fact]
    public async Task List_Returns_Populated_Envelope() {
        var (channel, clientFactory) = _factory.CreateGrpcChannelWithClient();
        var client = channel.CreateGrpcService<IResourceService<Student, Student, Student, Student>>(clientFactory);

        var created = await client.CreateAsync(new() { FullName = "GrpcListStudent" });

        var result = await client.ListAsync(new());

        Assert.NotNull(result);
        Assert.NotNull(result.Entities);
        var listed = Assert.Single(result.Entities, s => s.CanonicalName == created!.CanonicalName);
        Assert.Equal("GrpcListStudent", listed.FullName);
        Assert.NotNull(result.TotalSize);
        Assert.True(result.TotalSize >= result.Entities.Count);
        Assert.True(string.IsNullOrEmpty(result.NextPageToken));
    }

    [Theory]
    [InlineData(TotalSizeMode.Estimated)]
    [InlineData(TotalSizeMode.None)]
    [InlineData(TotalSizeMode.Exact)]
    public async Task List_PagedStudents_PreservesTotalPresenceAndContinuation(TotalSizeMode mode) {
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.PostConfigure<SchemataResourceOptions>(options => options.TotalSize = mode)));
        using var http = factory.CreateClient(new() { BaseAddress = new("http://localhost") });
        using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        var clientFactory = ClientFactory.Create(factory.Services.GetRequiredService<BinderConfiguration>());
        var client = channel.CreateGrpcService<IResourceService<Student, Student, Student, Student>>(clientFactory);
        var fullName = $"CountPresence{mode}";
        var filter = $"full_name=\"{fullName}\"";
        var one = await client.CreateAsync(new() { FullName = fullName });
        var two = await client.CreateAsync(new() { FullName = fullName });

        var first = await client.ListAsync(new() { Filter = filter, PageSize = 1 });
        Assert.Equal(mode == TotalSizeMode.Exact ? 2 : (int?)null, first.TotalSize);
        var firstRow = Assert.Single(first.Entities!);
        Assert.Contains(firstRow.CanonicalName, new[] { one!.CanonicalName, two!.CanonicalName });
        Assert.False(string.IsNullOrEmpty(first.NextPageToken));

        var second = await client.ListAsync(new() {
            Filter = filter, PageSize = 1, PageToken = first.NextPageToken,
        });
        Assert.Equal(mode == TotalSizeMode.Exact ? 2 : (int?)null, second.TotalSize);
        var secondRow = Assert.Single(second.Entities!);
        Assert.Contains(secondRow.CanonicalName, new[] { one.CanonicalName, two.CanonicalName });
        Assert.NotEqual(firstRow.CanonicalName, secondRow.CanonicalName);
        Assert.True(string.IsNullOrEmpty(second.NextPageToken));
    }

    [Fact]
    public async Task Get_Rpc_Dispatches_To_Explicit_Service_Interface_Implementation() {
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddScoped<ResourceService<Student, Student, Student, Student>, CustomStudentService>()));
        using var http = factory.CreateClient(new() { BaseAddress = new("http://localhost") });
        using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        var clientFactory = ClientFactory.Create(factory.Services.GetRequiredService<BinderConfiguration>());
        var client = channel.CreateGrpcService<IResourceService<Student, Student, Student, Student>>(clientFactory);
        var name = $"students/{Guid.NewGuid():N}";

        var result = await client.GetAsync(new() { CanonicalName = name });

        Assert.Equal(name, result.CanonicalName);
        Assert.Equal("Explicit interface implementation", result.FullName);
    }

    [Fact]
    public async Task Create_ThenGet_ReturnsEntity() {
        var (channel, clientFactory) = _factory.CreateGrpcChannelWithClient();
        var client = channel.CreateGrpcService<IResourceService<Student, Student, Student, Student>>(clientFactory);

        var created = await client.CreateAsync(new() { FullName = "GrpcStudent" });
        Assert.NotNull(created);
        Assert.Equal("GrpcStudent", created.FullName);
        Assert.NotEqual(Guid.Empty, created.Uid);
        Assert.StartsWith("students/", created.CanonicalName);

        var fetched = await client.GetAsync(new() { CanonicalName = created.CanonicalName });
        Assert.Equal(created.FullName, fetched.FullName);
        Assert.Equal(created.Uid, fetched.Uid);
        Assert.Equal(created.CanonicalName, fetched.CanonicalName);
    }

    [Theory]
    [InlineData(null, true, true)]
    [InlineData("*", true, true)]
    [InlineData("", false, false)]
    [InlineData("uid", false, false)]
    [InlineData("full_name", true, false)]
    [InlineData("uid,full_name", true, false)]
    public async Task Update_MaskControlsPersistedBusinessFields(
        string? mask,
        bool    updatesName,
        bool    replacesPopulatedFields
    ) {
        var (channel, clientFactory) = _factory.CreateGrpcChannelWithClient();
        var client = channel.CreateGrpcService<IResourceService<Student, Student, Student, Student>>(clientFactory);
        var original = $"Mask-{Guid.NewGuid():n}";
        var created = await client.CreateAsync(new() { FullName = original, Age = 7, Grade = 3 });
        Assert.NotNull(created);

        var updated = await client.UpdateAsync(new() {
            CanonicalName = created.CanonicalName, FullName = "Changed", Age = 42, Grade = 9, UpdateMask = mask,
        });

        Assert.NotNull(updated);
        var fetched = await client.GetAsync(new() { CanonicalName = created.CanonicalName });
        Assert.Equal(updatesName ? "Changed" : original, fetched.FullName);
        Assert.Equal(replacesPopulatedFields ? 42 : 7, fetched.Age);
        Assert.Equal(replacesPopulatedFields ? 9 : 3, fetched.Grade);
        Assert.Equal(created.Uid, fetched.Uid);
        Assert.Equal(created.CanonicalName, fetched.CanonicalName);
    }

    [Fact]
    public async Task Delete_MissingStudent_WithAllowMissing_Succeeds() {
        var (channel, clientFactory) = _factory.CreateGrpcChannelWithClient();
        var client = channel.CreateGrpcService<IResourceService<Student, Student, Student, Student>>(clientFactory);

        // A hard delete resolves to an empty message per AIP-135; allow_missing
        // suppresses NotFound for a name that never existed. Proto has no null
        // message, so the empty response carries no resource state.
        var deleted = await client.DeleteAsync(new() {
            CanonicalName = "students/does-not-exist",
            AllowMissing  = true,
        });

        Assert.True(string.IsNullOrEmpty(deleted?.CanonicalName));
    }

    private sealed class CustomStudentService(IServiceProvider services, IHttpContextAccessor accessor)
        : ResourceService<Student, Student, Student, Student>(services, accessor),
          IResourceService<Student, Student, Student, Student>
    {
        ValueTask<Student> IResourceService<Student, Student, Student, Student>.GetAsync(
            GetRequest request, CallContext context
        ) {
            return ValueTask.FromResult(new Student {
                CanonicalName = request.CanonicalName,
                FullName = "Explicit interface implementation",
            });
        }
    }
}
