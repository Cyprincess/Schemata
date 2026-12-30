using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Common;
using Schemata.Resource.Grpc.Integration.Tests.Fixtures;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Tests.ResourceTransport;
using Schemata.Transport.Grpc;
using Xunit;

namespace Schemata.Resource.Grpc.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ReturnedResourceParentShould
{
    [Fact]
    public async Task Method_Returning_Another_Resource_Uses_Its_Parent_And_Replays_Without_Another_Write() {
        using var baseline = new WebAppFactory();
        using var host = baseline.WithWebHostBuilder(builder => builder.UseSetting("ForeignMethod", "true"));
        using var http = host.CreateClient(new() { BaseAddress = new("http://localhost") });
        using var createdStudent = await http.PostAsJsonAsync("/v1/students", new { full_name = "source", age = 20 });
        Assert.Equal(HttpStatusCode.Created, createdStudent.StatusCode);
        var source = (await createdStudent.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString();
        using var createdRecord = await http.PostAsJsonAsync("/v1/parents/allowed/records", new { note = "destination" });
        Assert.Equal(HttpStatusCode.Created, createdRecord.StatusCode);
        var target = (await createdRecord.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString();

        using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        var model = host.Services.GetRequiredService<ResourceGrpcModel>().Model;
        var rpc = new Method<ReturnRecord, ReturnedRecord>(MethodType.Unary, GrpcResourceNaming.ServiceFullName(typeof(Student)),
            GrpcResourceNaming.CustomMethodName(ResourceNameDescriptor.ForType<Student>(), "returnRecord"),
            GrpcMarshallers.Create<ReturnRecord>(model), GrpcMarshallers.Create<ReturnedRecord>(model));
        for (var attempt = 0; attempt < 2; attempt++) {
            using var call = channel.CreateCallInvoker().AsyncUnaryCall(rpc, null, new(),
                new() { CanonicalName = source, RequestId = "return-record" });
            var detail = await call.ResponseAsync;
            Assert.Equal(target, detail.CanonicalName);
            Assert.Equal("parents/allowed", detail.Parent);
        }

        await using var db = await host.Services.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync();
        Assert.Equal(21, await db.Students.Where(row => row.CanonicalName == source).Select(row => row.Age).SingleAsync());
    }
}
