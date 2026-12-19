#nullable enable

using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProtoBuf.Grpc.Client;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Resource.Grpc;
using Schemata.Resource.Grpc.Integration.Tests.Fixtures;
using Schemata.Resource.Http.Integration.Tests.Fixtures;
using Schemata.Resource.Skeleton.Advisors;
using Xunit;

namespace Schemata.Resource.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class AddressedUpdateShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_On_Missing_Commits_Only_The_Addressed_Leaf_And_Parent(bool grpc) {
        const string target = "parents/allowed/records/requested";
        using var baseline = new WebAppFactory();
        using var host = baseline.WithWebHostBuilder(builder => {
            builder.UseSetting("ParentGrpc", "true");
            builder.ConfigureTestServices(services => {
                services.AddSingleton<IResourceCreateAdvisor<ParentedRecord, ParentedRecordRequest, ParentedRecord>, UseAddressedName>();
                services.AddSingleton<IRepositoryAddAdvisor<ParentedRecord>, Admission>();
            });
        });
        using var http = host.CreateClient(new() { BaseAddress = new("http://localhost") });

        if (grpc) {
            using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
            var client = channel.CreateGrpcService<IResourceService<ParentedRecord, ParentedRecordRequest, ParentedRecord, ParentedRecord>>(
                ResourceTestClients.Create(host.Services));
            async Task<ParentedRecord?> Update(string? note, string mask = "ignored_on_missing") => await client.UpdateAsync(new() {
                CanonicalName = target, Parent = "parents/untrusted", Note = note, AllowMissing = true, UpdateMask = mask,
            });
            foreach (var input in new[] { "other-leaf", "other-parent", null }) {
                var error = await Assert.ThrowsAsync<RpcException>(() => Update(input));
                Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
            }
            Assert.Null((await Update("skip"))?.CanonicalName);
            var created = await Update("created");
            Assert.Equal(target, created?.CanonicalName);
            Assert.Equal("allowed", created?.ParentId);
            Assert.Equal("created", (await client.GetAsync(new() { CanonicalName = target })).Note);
            Assert.Equal("updated", (await Update("updated", "note"))?.Note);
        } else {
            var path = $"/v1/{target}";
            foreach (var input in new[] { "other-leaf", "other-parent", null }) {
                using var denied = await http.PatchAsJsonAsync(path, new { allow_missing = true, note = input });
                Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
            }
            using var skipped = await http.PatchAsJsonAsync(path, new { allow_missing = true, note = "skip" });
            Assert.Equal(HttpStatusCode.NoContent, skipped.StatusCode);
            using var created = await http.PatchAsJsonAsync(path, new {
                allow_missing = true, update_mask = "ignored_on_missing", parent = "parents/untrusted", note = "created",
            });
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
            var detail = await created.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(target, detail.GetProperty("name").GetString());
            Assert.Equal("allowed", detail.GetProperty("parent_id").GetString());
            var read = await http.GetFromJsonAsync<JsonElement>(path);
            Assert.Equal("created", read.GetProperty("note").GetString());
            using var existing = await http.PatchAsJsonAsync(path, new { allow_missing = true, update_mask = "note", note = "updated" });
            Assert.Equal(HttpStatusCode.OK, existing.StatusCode);
        }

        await using var db = await host.Services.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync();
        var persisted = Assert.Single(await db.ParentedRecords.ToListAsync());
        Assert.Equal(target, persisted.CanonicalName);
        Assert.Equal("requested", persisted.Name);
        Assert.Equal("allowed", persisted.ParentId);
        Assert.Equal("updated", persisted.Note);
    }

    private sealed class UseAddressedName : IResourceCreateAdvisor<ParentedRecord, ParentedRecordRequest, ParentedRecord>
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, ParentedRecordRequest request, ParentedRecord entity,
            ClaimsPrincipal? principal, HandledResponse<CreateResultBase<ParentedRecord>> handled, CancellationToken ct = default) {
            if (request.CanonicalName is { } name && ResourceNameDescriptor.ForType<ParentedRecord>().ParseCanonicalName(name) is { } target) {
                entity.Name = target.LeafName;
            }
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class Admission : IRepositoryAddAdvisor<ParentedRecord>
    {
        public int Order => 1;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, IRepository<ParentedRecord> repository,
            ParentedRecord entity, MutationOptions options, CancellationToken ct) {
            switch (entity.Note) {
                case null:
                    throw new Schemata.Abstractions.Exceptions.InvalidArgumentException();
                case "skip":
                    return Task.FromResult(AdviseResult.Handle);
                case "other-leaf":
                    entity.Name = "substitute";
                    break;
                case "other-parent":
                    entity.ParentId = "substitute";
                    break;
            }
            return Task.FromResult(AdviseResult.Continue);
        }
    }
}
