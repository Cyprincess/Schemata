using System;
using System.Linq;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProtoBuf.Grpc;
using ProtoBuf.Grpc.Client;
using Schemata.Common;
using Schemata.Resource.Grpc.Integration.Tests.Fixtures;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Resource.Integration.Tests.Fixtures;
using Schemata.Tests.ResourceTransport;
using Schemata.Transport.Grpc;
using Xunit;

namespace Schemata.Resource.Grpc.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ResourceTargetBindingShould
{
    private const string Record = ParentedRecordActions.Record;
    private const string Sibling = ParentedRecordActions.Sibling;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shared_Message_Verbs_Authorize_And_Mutate_Their_Own_Targets(bool reverse) {
        using var baseline = new WebAppFactory();
        using var host = SecureHost(baseline, reverse);
        using var http = host.CreateClient(new() { BaseAddress = new("http://localhost") });
        using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        await SeedAsync(host);

        await CallMethodAsync(host, channel, "mark", new() { CanonicalName = Record }, Credentials());
        await CallMethodAsync(host, channel, "markAll", new() { Parent = "parents/sibling", CanonicalName = Record }, Credentials());
        var denied = await Assert.ThrowsAsync<RpcException>(() =>
            CallMethodAsync(host, channel, "markAll", new() { Parent = "parents/allowed" }, Credentials()));
        Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);
        var noParent = await Assert.ThrowsAsync<RpcException>(() =>
            CallMethodAsync(host, channel, "markAll", new() { CanonicalName = Sibling }, Credentials()));
        Assert.Equal(StatusCode.PermissionDenied, noParent.StatusCode);
        var missing = await Assert.ThrowsAsync<RpcException>(() =>
            CallMethodAsync(host, channel, "mark", new() { Parent = "parents/allowed" }, Credentials()));
        Assert.Equal(StatusCode.InvalidArgument, missing.StatusCode);

        await using var db = await OpenDbAsync(host);
        Assert.Equal("initial:instance", (await db.ParentedRecords.SingleAsync(row => row.CanonicalName == Record)).Note);
        Assert.Equal("initial:collection", (await db.ParentedRecords.SingleAsync(row => row.CanonicalName == Sibling)).Note);
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("hidden")]
    public async Task Update_Replay_Uses_Current_Row_Policy_Without_Repeating_The_Mutation(string revocation) {
        using var baseline = new WebAppFactory();
        using var host = SecureHost(baseline);
        using var http = host.CreateClient(new() { BaseAddress = new("http://localhost") });
        using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        await SeedAsync(host);
        var id = Guid.NewGuid().ToString();
        var client = channel.CreateGrpcService<IResourceService<ParentedRecord, ParentedRecordRequest, ParentedRecord, ParentedRecord>>(
            ResourceTestClients.Create(host.Services));
        ParentedRecordRequest Request() => new() { CanonicalName = Record, RequestId = id, Note = "changed" };

        Assert.Equal("changed", (await client.UpdateAsync(Request(), new CallContext(Credentials())))?.Note);
        await SetNoteAsync(host, "intervening");
        Assert.Equal("changed", (await client.UpdateAsync(Request(), new CallContext(Credentials())))?.Note);
        Assert.Equal("intervening", await ReadNoteAsync(host));
        await SetNoteAsync(host, revocation);
        var denied = await Assert.ThrowsAsync<RpcException>(() => client.UpdateAsync(Request(), new CallContext(Credentials())).AsTask());
        Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);
        Assert.Equal(revocation, await ReadNoteAsync(host));
    }

    [Fact]
    public async Task Method_Replay_Is_Issuer_Bound_And_Stops_Disclosing_After_Row_Revocation() {
        using var baseline = new WebAppFactory();
        using var host = SecureHost(baseline);
        using var http = host.CreateClient(new() { BaseAddress = new("http://localhost") });
        using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        await SeedAsync(host);
        var id = Guid.NewGuid().ToString();
        Task<ParentedRecord> InvokeAsync(string issuer) => CallMethodAsync(host, channel, "mark",
            new() { CanonicalName = Record, RequestId = id }, Credentials(issuer));

        Assert.Equal("initial:instance", (await InvokeAsync("https://issuer-one.example")).Note);
        Assert.Equal("initial:instance", (await InvokeAsync("https://issuer-one.example")).Note);
        Assert.Equal("initial:instance:instance", (await InvokeAsync("https://issuer-two.example")).Note);
        await SetNoteAsync(host, "revoked");
        var denied = await Assert.ThrowsAsync<RpcException>(() => InvokeAsync("https://issuer-one.example"));
        Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);
        Assert.Equal("revoked", await ReadNoteAsync(host));
    }

    private static WebApplicationFactory<Program> SecureHost(WebAppFactory baseline, bool reverse = false) =>
        baseline.WithWebHostBuilder(builder => builder.UseSetting("ParentActions", reverse ? "reverse" : "forward"));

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

    private static CallOptions Credentials(string issuer = "https://issuer-one.example") => new(new Metadata {
        { "x-test-auth", "valid" }, { "x-test-subject", "same-subject" }, { "x-test-issuer", issuer },
    });

    private static Task<TestDbContext> OpenDbAsync(WebApplicationFactory<Program> host) =>
        host.Services.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync();

    private static async Task SeedAsync(WebApplicationFactory<Program> host) {
        await using var db = await OpenDbAsync(host);
        await ParentedRecordActions.SeedAsync(db);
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
