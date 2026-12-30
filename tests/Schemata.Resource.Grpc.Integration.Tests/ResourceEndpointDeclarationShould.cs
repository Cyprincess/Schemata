using System;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using ProtoBuf.Grpc.Client;
using Schemata.Resource.Grpc.Integration.Tests.Fixtures;
using Schemata.Tests.Fixtures;
using Schemata.Tests.ResourceTransport;
using Xunit;

namespace Schemata.Resource.Grpc.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ResourceEndpointDeclarationShould
{
    [Fact]
    public async Task GrpcDeclaration_AddResourceExposesRpcAndReflection_WithoutHttpRoute() {
        using var baseline = new WebAppFactory();
        using var host = baseline.WithWebHostBuilder(builder => builder.UseSetting("GrpcResourceDeclaration", "true"));
        using var http = host.CreateClient(new() { BaseAddress = new("http://localhost") });
        using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        var client = channel.CreateGrpcService<IResourceService<GrpcNote, GrpcNote, GrpcNote, GrpcNote>>(
            ResourceTestClients.Create(host.Services));

        var created = Assert.IsType<GrpcNote>(await client.CreateAsync(new() { Label = "gRPC declaration" }));
        Assert.StartsWith("grpcNotes/consumer-", created.CanonicalName);
        var fetched = await client.GetAsync(new() { CanonicalName = created.CanonicalName });
        Assert.Equal(created.CanonicalName, fetched.CanonicalName);
        Assert.Equal("gRPC declaration", fetched.Label);
        using var active = await http.PostAsJsonAsync("/v1/httpNotes", new { label = "mapped on HTTP" });
        Assert.Equal(HttpStatusCode.Created, active.StatusCode);
        using var list = await http.GetAsync("/v1/grpcNotes");
        Assert.Equal(HttpStatusCode.NotFound, list.StatusCode);
        using var get = await http.GetAsync($"/v1/{created.CanonicalName}");
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        using var post = await http.PostAsJsonAsync("/v1/grpcNotes", new { label = "excluded" });
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);

        var service = await ReflectionClient.Discover(channel.CreateCallInvoker(), $"{typeof(GrpcNote).Namespace}.GrpcNoteService");
        Assert.Equal(new[] { "CreateGrpcNote", "DeleteGrpcNote", "GetGrpcNote", "ListGrpcNotes", "UpdateGrpcNote" },
            service.Methods.Select(method => method.Name).OrderBy(name => name, StringComparer.Ordinal));
    }
}
