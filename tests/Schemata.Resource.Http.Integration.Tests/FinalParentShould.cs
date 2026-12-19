using System;
using System.Linq.Expressions;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ProtoBuf.Grpc.Client;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Messaging.Skeleton;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Resource.Grpc;
using Schemata.Resource.Grpc.Integration.Tests.Fixtures;
using Schemata.Resource.Http.Integration.Tests.Fixtures;
using Schemata.Security.Skeleton;
using Xunit;

namespace Schemata.Resource.Http.Integration.Tests;

[Trait("Category", "Integration")]
public class FinalParentShould
{
    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Create_Does_Not_Build_An_Entitlement_Query_But_Still_Checks_The_Parent() {
        using var factory = new WebAppFactory();
        using var host = factory.WithWebHostBuilder(builder => {
            builder.UseSetting("ParentActions", "forward");
            builder.ConfigureTestServices(services => services.Replace(
                ServiceDescriptor.Singleton<IEntitlementProvider<ParentedRecord, ParentedRecordRequest>, UnexpectedEntitlement>()));
        });
        using var http = host.CreateClient();
        http.DefaultRequestHeaders.Add("X-Test-Auth", "valid");
        http.DefaultRequestHeaders.Add("X-Test-Subject", "create-parent");

        using var denied = await http.PostAsJsonAsync("/v1/parents/denied/records", new { note = "denied" });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var allowed = await http.PostAsJsonAsync("/v1/parents/allowed/records", new { note = "admitted" });
        Assert.Equal(HttpStatusCode.Created, allowed.StatusCode);

        await using var db = await host.Services.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync();
        var row = Assert.Single(await db.ParentedRecords.ToListAsync());
        Assert.Equal("admitted", row.Note);
        Assert.Equal("allowed", row.ParentId);
    }

    private sealed class UnexpectedEntitlement : IEntitlementProvider<ParentedRecord, ParentedRecordRequest>
    {
        public Task<Expression<Func<ParentedRecord, bool>>?> GenerateEntitlementExpressionAsync(
            AccessContext<ParentedRecordRequest> context, ClaimsPrincipal? principal, CancellationToken ct = default) =>
            throw new InvalidOperationException($"Unexpected query for {context.Operation}.");
    }

    [Theory]
    [InlineData("dispatcher")]
    [InlineData("http")]
    [InlineData("grpc")]
    public async Task Create_WithSeparateDto_AuthorizesOnlyThePersistedParent(string transport) {
        using var baseline = new WebAppFactory();
        using var host = baseline.WithWebHostBuilder(builder => builder.UseSetting("ParentGrpc", transport == "grpc" ? "true" : "false"));
        using var http = host.CreateClient(new() { BaseAddress = new("http://localhost") });
        if (transport == "http") {
            using var denied = await http.PostAsJsonAsync("/v1/parents/denied/records", new { parent = "parents/allowed" });
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            using var allowed = await http.PostAsJsonAsync("/v1/parents/allowed/records", new { parent = "parents/denied" });
            Assert.Equal(HttpStatusCode.Created, allowed.StatusCode);
        } else if (transport == "grpc") {
            using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
            var client = channel.CreateGrpcService<IResourceService<ParentedRecord, ParentedRecordRequest, ParentedRecord, ParentedRecord>>(
                ResourceTestClients.Create(host.Services));
            var denied = await Assert.ThrowsAsync<RpcException>(async () => await client.CreateAsync(new() { Parent = "parents/denied" }));
            Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);
            var allowed = await client.CreateAsync(new() { Parent = "parents/allowed" });
            Assert.Equal("allowed", allowed!.ParentId);
        } else {
            using var scope = host.Services.CreateScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            await Assert.ThrowsAsync<PermissionDeniedException>(() => dispatcher.SendAsync<CreateResourceRequest<ParentedRecord, ParentedRecordRequest, ParentedRecord>, CreateResultBase<ParentedRecord>>(
                new(new() { Parent = "parents/denied" }, null)));
            var allowed = await dispatcher.SendAsync<CreateResourceRequest<ParentedRecord, ParentedRecordRequest, ParentedRecord>, CreateResultBase<ParentedRecord>>(
                new(new() { Parent = "parents/allowed" }, null));
            Assert.Equal("allowed", allowed.Detail!.ParentId);
        }
        using var verification = host.Services.CreateScope();
        await using var database = await verification.ServiceProvider.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync();
        var persisted = Assert.Single(await database.ParentedRecords.ToListAsync());
        Assert.Equal("allowed", persisted.ParentId);
        Assert.StartsWith("parents/allowed/records/", persisted.CanonicalName);
    }
}
