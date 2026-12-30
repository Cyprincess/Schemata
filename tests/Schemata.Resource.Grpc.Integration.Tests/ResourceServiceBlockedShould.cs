using System.Threading.Tasks;
using ProtoBuf.Grpc.Client;
using Schemata.Abstractions.Resource;
using Schemata.Resource.Grpc.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Resource.Grpc.Integration.Tests;

[Collection("GrpcIntegration")]
public sealed class ResourceServiceBlockedShould(WebAppFactory factory)
{
    [Fact]
    public async Task List_Default_Advisors_Return_The_Requested_Empty_Collection() {
        await using var empty = new WebAppFactory();
        var (channel, clients) = empty.CreateGrpcChannelWithClient();
        using var ownedChannel = channel;
        var client = channel.CreateGrpcService<IResourceService<Student, Student, Student, Student>>(clients);

        var page = await client.ListAsync(new());

        Assert.NotNull(page);
        Assert.Empty(page.Entities ?? []);
        Assert.Null(page.NextPageToken);
    }

    [Fact]
    public async Task Create_Default_Advisors_Return_The_Stored_Resource() {
        var (channel, clients) = factory.CreateGrpcChannelWithClient();
        using var ownedChannel = channel;
        var client = channel.CreateGrpcService<IResourceService<Student, Student, Student, Student>>(clients);
        const string label = "DefaultAdvisors";

        var created = Assert.IsType<Student>(await client.CreateAsync(new() { FullName = label }));
        Assert.NotNull(created.CanonicalName);
        var stored = Assert.IsType<Student>(await client.GetAsync(new GetRequest { CanonicalName = created.CanonicalName }));

        Assert.Equal(created.CanonicalName, stored.CanonicalName);
        Assert.Equal(created.Uid, stored.Uid);
        Assert.Equal(label, stored.FullName);
    }
}
