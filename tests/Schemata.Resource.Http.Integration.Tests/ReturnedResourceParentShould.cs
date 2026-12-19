#nullable enable

using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Messaging.Skeleton;
using Schemata.Resource.Grpc;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Resource.Http.Integration.Tests.Fixtures;
using Schemata.Transport.Grpc;
using Xunit;

namespace Schemata.Resource.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ReturnedResourceParentShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Method_Returning_Another_Resource_Uses_Its_Parent_And_Replays_Without_Another_Write(bool grpc) {
        using var factory = new WebAppFactory();
        using var host = factory.WithWebHostBuilder(builder => builder.UseSetting("ForeignMethod", "true"));
        using var http = host.CreateClient(new() { BaseAddress = new("http://localhost") });
        using var createdStudent = await http.PostAsJsonAsync("/v1/students", new { full_name = "source", age = 20 });
        Assert.Equal(HttpStatusCode.Created, createdStudent.StatusCode);
        var source = (await createdStudent.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString();
        using var createdRecord = await http.PostAsJsonAsync("/v1/parents/allowed/records", new { note = "destination" });
        Assert.Equal(HttpStatusCode.Created, createdRecord.StatusCode);
        var target = (await createdRecord.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString();

        if (grpc) {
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
        } else {
            for (var attempt = 0; attempt < 2; attempt++) {
                using var response = await http.PostAsJsonAsync($"/v1/{source}:returnRecord", new { request_id = "return-record" });
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var detail = await response.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(target, detail.GetProperty("name").GetString());
                Assert.Equal("parents/allowed", detail.GetProperty("parent").GetString());
            }
        }

        await using var db = await host.Services.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync();
        Assert.Equal(21, await db.Students.Where(row => row.CanonicalName == source).Select(row => row.Age).SingleAsync());
    }
}

public sealed class ReturnRecord : ICanonicalName, IRequestIdentification, IRequestPrincipal, ICommand<ReturnedRecord>
{
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
    public string? RequestId { get; set; }

    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; }
}

public sealed class ReturnedRecord : ICanonicalName, IChild
{
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
    public string? Parent { get; set; }
}

public sealed class ReturnRecordHandler(IDbContextFactory<TestDbContext> database) : IRequestHandler<ReturnRecord, ReturnedRecord>
{
    public async Task<ReturnedRecord> HandleAsync(ReturnRecord request, AdviceContext ctx, CancellationToken ct = default) {
        await using var db = await database.CreateDbContextAsync(ct);
        var student = await db.Students.SingleAsync(row => row.CanonicalName == request.CanonicalName, ct);
        var record = await db.ParentedRecords.SingleAsync(row => row.Note == "destination", ct);
        student.Age++;
        await db.SaveChangesAsync(ct);
        return new() { Name = record.Name, CanonicalName = record.CanonicalName, Parent = "parents/stale" };
    }
}
