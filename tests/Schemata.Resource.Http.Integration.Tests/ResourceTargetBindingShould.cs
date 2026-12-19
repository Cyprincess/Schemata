#nullable enable

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProtoBuf.Grpc;
using ProtoBuf.Grpc.Client;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Messaging.Skeleton;
using Schemata.Resource.Grpc;
using Schemata.Resource.Grpc.Integration.Tests.Fixtures;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Resource.Http.Integration.Tests.Fixtures;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Transport.Grpc;
using Xunit;

namespace Schemata.Resource.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ResourceTargetBindingShould
{
    private const string Record = "parents/allowed/records/one";
    private const string Sibling = "parents/sibling/records/two";

    [Theory]
    [InlineData(false, "http")]
    [InlineData(true, "http")]
    [InlineData(false, "grpc")]
    [InlineData(true, "grpc")]
    [InlineData(false, "direct")]
    [InlineData(true, "direct")]
    public async Task Shared_Message_Verbs_Authorize_And_Mutate_Their_Own_Targets(bool reverse, string surface) {
        using var baseline = new WebAppFactory();
        using var host = SecureHost(baseline, reverse);
        using var http = host.CreateClient(new() { BaseAddress = new("http://localhost") });
        using var grpc = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        await SeedAsync(host);

        if (surface == "http") {
            Authenticate(http);
            using var instance = await http.PostAsJsonAsync($"/v1/{Record}:mark", new { name = Sibling });
            Assert.Equal(HttpStatusCode.OK, instance.StatusCode);
            using var collection = await http.PostAsJsonAsync("/v1/parents/sibling/records:markAll?parent=parents/allowed",
                new { parent = "parents/allowed", name = Record });
            Assert.Equal(HttpStatusCode.OK, collection.StatusCode);
            using var denied = await http.PostAsJsonAsync("/v1/parents/allowed/records:markAll", new { parent = "parents/sibling" });
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            using var missing = await http.PostAsJsonAsync("/v1/parents/allowed/records:mark", new { name = Record });
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        } else if (surface == "grpc") {
            await CallMethodAsync(host, grpc, "mark", new() { CanonicalName = Record }, Credentials());
            await CallMethodAsync(host, grpc, "markAll", new() { Parent = "parents/sibling", CanonicalName = Record }, Credentials());
            var denied = await Assert.ThrowsAsync<RpcException>(() =>
                CallMethodAsync(host, grpc, "markAll", new() { Parent = "parents/allowed" }, Credentials()));
            Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);
            var noParent = await Assert.ThrowsAsync<RpcException>(() =>
                CallMethodAsync(host, grpc, "markAll", new() { CanonicalName = Sibling }, Credentials()));
            Assert.Equal(StatusCode.PermissionDenied, noParent.StatusCode);
            var missing = await Assert.ThrowsAsync<RpcException>(() =>
                CallMethodAsync(host, grpc, "mark", new() { Parent = "parents/allowed" }, Credentials()));
            Assert.Equal(StatusCode.InvalidArgument, missing.StatusCode);
        } else {
            using var scope = host.Services.CreateScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            var principal = new ClaimsPrincipal(new ClaimsIdentity([], TestAuthHandler.TestScheme));
            await SendAsync("mark", Record, new() { CanonicalName = Sibling });
            await SendAsync("markAll", null, new() { Parent = "parents/allowed", CanonicalName = Record }, "parents/sibling");
            await Assert.ThrowsAsync<PermissionDeniedException>(() =>
                SendAsync("markAll", null, new() { Parent = "parents/sibling" }, "parents/allowed"));
            await Assert.ThrowsAsync<PermissionDeniedException>(() =>
                SendAsync("markAll", null, new() { Parent = "parents/sibling" }));
            await Assert.ThrowsAsync<ValidationException>(() => SendAsync("mark", null, new() { Parent = "parents/allowed" }));

            Task<ParentedRecord> SendAsync(string verb, string? name, ParentedRecordAction request, string? parent = null) =>
                dispatcher.SendAsync<ResourceMethodRequest<ParentedRecord, ParentedRecordAction, ParentedRecord>, ParentedRecord>(
                    new(verb, name, request, principal, parent));
        }

        await using var db = await OpenDbAsync(host);
        Assert.Equal("initial:instance", (await db.ParentedRecords.SingleAsync(row => row.CanonicalName == Record)).Note);
        Assert.Equal("initial:collection", (await db.ParentedRecords.SingleAsync(row => row.CanonicalName == Sibling)).Note);
    }

    [Fact]
    public async Task Http_List_Uses_Only_The_Parent_In_The_Route() {
        using var host = new WebAppFactory();
        using var http = host.CreateClient();
        await SeedAsync(host);

        string[] queries = ["", "?parent=", "?parent=parents%2Fallowed", "?parent=parents%2Fsibling"];
        foreach (var query in queries) {
            using var response = await http.GetAsync($"/v1/parents/allowed/records{query}");
            response.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var row = Assert.Single(body.RootElement.GetProperty("records").EnumerateArray());
            Assert.Equal(Record, row.GetProperty("name").GetString());
        }
    }

    [Fact]
    public async Task Http_List_Cursor_Cannot_Be_Used_On_A_Sibling_Route() {
        using var host = new WebAppFactory();
        using var http = host.CreateClient();
        await SeedAsync(host);
        await using (var db = await OpenDbAsync(host)) {
            db.ParentedRecords.Add(new() { Uid = Guid.NewGuid(), Name = "three", CanonicalName = "parents/allowed/records/three", ParentId = "allowed" });
            await db.SaveChangesAsync();
        }

        using var first = await http.GetAsync("/v1/parents/allowed/records?page_size=1");
        first.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var token = Assert.IsType<string>(body.RootElement.GetProperty("next_page_token").GetString());

        using var sibling = await http.GetAsync($"/v1/parents/sibling/records?parent=parents%2Fallowed&page_token={Uri.EscapeDataString(token)}");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, sibling.StatusCode);
    }

    [Fact]
    public async Task Grpc_List_Requires_An_Explicit_Supported_Parent() {
        using var baseline = new WebAppFactory();
        using var host = baseline.WithWebHostBuilder(builder => builder.UseSetting("ParentGrpc", "true"));
        using var http = host.CreateClient(new() { BaseAddress = new("http://localhost") });
        using var grpc = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        await SeedAsync(host);
        var client = ResourceClient(host, grpc);

        string?[] invalidParents = [null, "", " ", "parents/-", "wrong/allowed"];
        foreach (var parent in invalidParents) {
            var error = await Assert.ThrowsAsync<RpcException>(() => client.ListAsync(new() { Parent = parent }).AsTask());
            Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
        }

        var allowed = await client.ListAsync(new() { Parent = "parents/allowed" });
        Assert.Equal(Record, Assert.Single(allowed.Entities!).CanonicalName);
        var sibling = await client.ListAsync(new() { Parent = "parents/sibling" });
        Assert.Equal(Sibling, Assert.Single(sibling.Entities!).CanonicalName);
    }

    [Theory]
    [InlineData("http", "revoked")]
    [InlineData("grpc", "revoked")]
    [InlineData("http", "hidden")]
    [InlineData("grpc", "hidden")]
    public async Task Update_Replay_Uses_Current_Row_Policy_Without_Repeating_The_Mutation(string surface, string revocation) {
        using var baseline = new WebAppFactory();
        using var host = SecureHost(baseline);
        using var http = host.CreateClient(new() { BaseAddress = new("http://localhost") });
        using var grpc = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        await SeedAsync(host);
        var id = Guid.NewGuid().ToString();

        if (surface == "http") {
            Authenticate(http);
            using var first = await http.PatchAsJsonAsync($"/v1/{Record}", new { request_id = id, note = "changed" });
            first.EnsureSuccessStatusCode();
            await SetNoteAsync(host, "intervening");
            using var replay = await http.PatchAsJsonAsync($"/v1/{Record}", new { request_id = id, note = "changed" });
            replay.EnsureSuccessStatusCode();
            Assert.Equal("changed", (await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("note").GetString());
            Assert.Equal("intervening", await ReadNoteAsync(host));
            await SetNoteAsync(host, revocation);
            using var denied = await http.PatchAsJsonAsync($"/v1/{Record}", new { request_id = id, note = "changed" });
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        } else {
            var client = ResourceClient(host, grpc);
            ParentedRecordRequest Request() => new() { CanonicalName = Record, RequestId = id, Note = "changed" };
            Assert.Equal("changed", (await client.UpdateAsync(Request(), new CallContext(Credentials())))?.Note);
            await SetNoteAsync(host, "intervening");
            Assert.Equal("changed", (await client.UpdateAsync(Request(), new CallContext(Credentials())))?.Note);
            Assert.Equal("intervening", await ReadNoteAsync(host));
            await SetNoteAsync(host, revocation);
            var denied = await Assert.ThrowsAsync<RpcException>(() => client.UpdateAsync(Request(), new CallContext(Credentials())).AsTask());
            Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);
        }

        Assert.Equal(revocation, await ReadNoteAsync(host));
    }

    [Theory]
    [InlineData("http")]
    [InlineData("grpc")]
    public async Task Method_Replay_Is_Issuer_Bound_And_Stops_Disclosing_After_Row_Revocation(string surface) {
        using var baseline = new WebAppFactory();
        using var host = SecureHost(baseline);
        using var http = host.CreateClient(new() { BaseAddress = new("http://localhost") });
        using var grpc = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        await SeedAsync(host);
        var id = Guid.NewGuid().ToString();

        if (surface == "http") {
            Authenticate(http);
            Assert.Equal("initial:instance", await InvokeHttpAsync("https://issuer-one.example"));
            Assert.Equal("initial:instance", await InvokeHttpAsync("https://issuer-one.example"));
            Assert.Equal("initial:instance:instance", await InvokeHttpAsync("https://issuer-two.example"));
            await SetNoteAsync(host, "revoked");
            using var denied = await InvokeHttpRequestAsync("https://issuer-one.example");
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        } else {
            Task<ParentedRecord> InvokeGrpcAsync(string issuer) => CallMethodAsync(host, grpc, "mark",
                new() { CanonicalName = Record, RequestId = id }, Credentials(issuer));
            Assert.Equal("initial:instance", (await InvokeGrpcAsync("https://issuer-one.example")).Note);
            Assert.Equal("initial:instance", (await InvokeGrpcAsync("https://issuer-one.example")).Note);
            Assert.Equal("initial:instance:instance", (await InvokeGrpcAsync("https://issuer-two.example")).Note);
            await SetNoteAsync(host, "revoked");
            var denied = await Assert.ThrowsAsync<RpcException>(() => InvokeGrpcAsync("https://issuer-one.example"));
            Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);
        }

        Assert.Equal("revoked", await ReadNoteAsync(host));

        async Task<HttpResponseMessage> InvokeHttpRequestAsync(string issuer) {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/{Record}:mark") {
                Content = JsonContent.Create(new { request_id = id }),
            };
            request.Headers.Add("X-Test-Issuer", issuer);
            return await http.SendAsync(request);
        }

        async Task<string?> InvokeHttpAsync(string issuer) {
            using var response = await InvokeHttpRequestAsync(issuer);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("note").GetString();
        }
    }

    [Fact]
    public async Task Create_Replay_Requires_Access_To_The_Committed_Row() {
        using var baseline = new WebAppFactory();
        using var host = SecureHost(baseline);
        using var http = host.CreateClient();
        Authenticate(http);
        var body = new { request_id = Guid.NewGuid().ToString(), note = "first" };

        using var first = await http.PostAsJsonAsync("/v1/parents/allowed/records", body);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        using var authorized = await http.PostAsJsonAsync("/v1/parents/allowed/records", body);
        Assert.Equal(HttpStatusCode.Created, authorized.StatusCode);
        var firstName = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString();
        Assert.Equal(firstName, (await authorized.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString());

        await using var db = await OpenDbAsync(host);
        var row = Assert.Single(await db.ParentedRecords.ToListAsync());
        row.Note = "revoked";
        await db.SaveChangesAsync();

        using var denied = await http.PostAsJsonAsync("/v1/parents/allowed/records", body);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("revoked", Assert.Single(await db.ParentedRecords.AsNoTracking().ToListAsync()).Note);
    }

    private static WebApplicationFactory<Program> SecureHost(WebAppFactory baseline, bool reverse = false) =>
        baseline.WithWebHostBuilder(builder => {
            builder.UseSetting("ParentGrpc", "true");
            builder.UseSetting("ParentActions", reverse ? "reverse" : "forward");
        });

    private static IResourceService<ParentedRecord, ParentedRecordRequest, ParentedRecord, ParentedRecord> ResourceClient(
        WebApplicationFactory<Program> host, GrpcChannel channel) =>
        channel.CreateGrpcService<IResourceService<ParentedRecord, ParentedRecordRequest, ParentedRecord, ParentedRecord>>(
            ResourceTestClients.Create(host.Services));

    private static async Task<ParentedRecord> CallMethodAsync(WebApplicationFactory<Program> host, GrpcChannel channel,
        string verb, ParentedRecordAction request, CallOptions options) {
        var model = host.Services.GetRequiredService<ResourceGrpcModel>().Model;
        var descriptor = ResourceNameDescriptor.ForType<ParentedRecord>();
        var method = new Method<ParentedRecordAction, ParentedRecord>(MethodType.Unary,
            GrpcResourceNaming.ServiceFullName(typeof(ParentedRecord)), GrpcResourceNaming.CustomMethodName(descriptor, verb),
            GrpcMarshallers.Create<ParentedRecordAction>(model), GrpcMarshallers.Create<ParentedRecord>(model));
        using var call = channel.CreateCallInvoker().AsyncUnaryCall(method, null, options, request);
        return await call.ResponseAsync;
    }

    private static void Authenticate(HttpClient http) {
        http.DefaultRequestHeaders.Add("X-Test-Auth", "valid");
        http.DefaultRequestHeaders.Add("X-Test-Subject", "same-subject");
    }

    private static CallOptions Credentials(string issuer = "https://issuer-one.example") => new(new Metadata {
        { "x-test-auth", "valid" }, { "x-test-subject", "same-subject" }, { "x-test-issuer", issuer },
    });

    private static Task<TestDbContext> OpenDbAsync(WebApplicationFactory<Program> host) =>
        host.Services.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync();

    private static async Task SeedAsync(WebApplicationFactory<Program> host) {
        await using var db = await OpenDbAsync(host);
        db.ParentedRecords.AddRange(
            new() { Uid = Guid.NewGuid(), Name = "one", CanonicalName = Record, ParentId = "allowed", Note = "initial" },
            new() { Uid = Guid.NewGuid(), Name = "two", CanonicalName = Sibling, ParentId = "sibling", Note = "initial" });
        await db.SaveChangesAsync();
    }

    private static async Task SetNoteAsync(WebApplicationFactory<Program> host, string note) {
        await using var db = await OpenDbAsync(host);
        var row = await db.ParentedRecords.SingleAsync(row => row.CanonicalName == Record);
        row.Note = note;
        await db.SaveChangesAsync();
    }

    private static async Task<string?> ReadNoteAsync(WebApplicationFactory<Program> host) {
        await using var db = await OpenDbAsync(host);
        return await db.ParentedRecords.Where(row => row.CanonicalName == Record).Select(row => row.Note).SingleAsync();
    }
}
