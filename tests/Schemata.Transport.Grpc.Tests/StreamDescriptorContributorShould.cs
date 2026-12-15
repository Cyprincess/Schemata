using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Messaging.Skeleton;
using Xunit;

namespace Schemata.Transport.Grpc.Tests;

public sealed class StreamDescriptorContributorShould
{
    [Trait("Category", "Integration")]
    [Fact]
    public async Task Merge_Only_Mapped_Methods_Under_The_Same_Service_Into_One_Descriptor() {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions {
            EnvironmentName = "Reflection", ContentRootPath = AppContext.BaseDirectory,
        });
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSchemataGrpcStream<ProbeRequest, ProbeItem>("schemata.StreamService", "Probe");
        builder.Services.AddSchemataGrpcStream<AlternateRequest, ProbeItem>("schemata.StreamService", "Alternate");
        builder.Services.AddSchemataPushGrpc();
        await using var app = builder.Build();
        app.MapSchemataGrpcStream<ProbeRequest, ProbeItem>();
        app.MapSchemataGrpcStream<AlternateRequest, ProbeItem>();
        await app.StartAsync();

        // Push is registered but not mapped, so a client must not discover it.
        var service = Assert.Single(app.Services.GetServices<IGrpcServiceDescriptorContributor>()
            .SelectMany(contributor => contributor.GetServiceDescriptors(app.Services)));

        Assert.Equal("StreamService", service.Name);
        Assert.Equal("schemata", service.File.Package);
        Assert.Equal(["Alternate", "Probe"], service.Methods.Select(method => method.Name).OrderBy(name => name));
        var probe = service.Methods.Single(method => method.Name == "Probe");
        var alternate = service.Methods.Single(method => method.Name == "Alternate");
        Assert.Equal(probe.OutputType, alternate.OutputType);
        Assert.NotEqual(probe.InputType, alternate.InputType);
        using var buffer = new MemoryStream();
        app.Services.GetRequiredService<StreamGrpcModel>().Model.Serialize(buffer, new ProbeItem { Value = 37 });
        var input = new CodedInputStream(buffer.ToArray());
        Assert.Equal(WireFormat.MakeTag(probe.OutputType.FindFieldByName("value").FieldNumber, WireFormat.WireType.Varint), input.ReadTag());
        Assert.Equal(37, input.ReadInt32());
        Assert.Equal(0u, input.ReadTag());
    }

    public sealed class ProbeRequest : IStreamRequest<ProbeItem> { public string Id { get; set; } = string.Empty; }
    public sealed class AlternateRequest : IStreamRequest<ProbeItem> { public string Key { get; set; } = string.Empty; }
    public sealed class ProbeItem { public int Value { get; set; } }
}
