using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Resource.Foundation;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Resource.Http.Integration.Tests.Fixtures;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Resource.Http.Integration.Tests;

[Trait("Category", "Integration")]
public class ResourceBuiltInMethodShould : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public ResourceBuiltInMethodShould(WebAppFactory factory) { _factory = factory; }

    [Fact]
    public async Task Undelete_Live_Resource_Returns_Conflict_Without_Changing_Row() {
        var name = await CreateTrashAsync("live-undelete");
        var client = _factory.CreateClient();

        var response = await client.PostAsync(
            $"/v1/{name}:undelete", new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var row = await FindTrashAsync(name);
        Assert.NotNull(row);
        Assert.Null(row.DeleteTime);
    }

    [Fact]
    public async Task Expunge_Live_Resource_Returns_PreconditionFailed_And_Keeps_The_Row() {
        var name = await CreateTrashAsync("live-expunge");
        using var client = _factory.CreateClient();
        using var response = await client.PostAsync(
            $"/v1/{name}:expunge", new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.PreconditionFailed, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var error = body.GetProperty("error");
        Assert.Equal("FAILED_PRECONDITION", error.GetProperty("status").GetString());
        var detail = Assert.Single(error.GetProperty("details").EnumerateArray(),
            item => item.GetProperty("@type").GetString() == "type.googleapis.com/google.rpc.PreconditionFailure");
        Assert.Equal("STATE_NOT_DELETED", Assert.Single(detail.GetProperty("violations").EnumerateArray())
            .GetProperty("subject").GetString());

        var row = await FindTrashAsync(name);
        Assert.NotNull(row);
        Assert.Null(row.DeleteTime);
    }

    [Fact]
    public async Task Undelete_And_Expunge_Missing_Resources_Return_NotFound() {
        var client = _factory.CreateClient();

        var undelete = await client.PostAsync(
            "/v1/trashes/missing:undelete", new StringContent("{}", Encoding.UTF8, "application/json"));
        var expunge = await client.PostAsync(
            "/v1/trashes/missing:expunge", new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.NotFound, undelete.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, expunge.StatusCode);
    }

    [Fact]
    public async Task Purge_Preview_Returns_Pending_Operation_And_Stages_Request_Arguments() {
        var response = await _factory.CreateClient().PostAsJsonAsync(
            "/v1/trashes:purge", new PurgeResourceRequest<Trash> { Filter = "*", Language = "aip", Force = false });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var operation = await response.Content.ReadFromJsonAsync<Operation>(SchemataJson.Default);
        Assert.NotNull(operation);
        Assert.False(operation.Done);

        using var scope = _factory.Services.CreateScope();
        var executions = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
        // Select the execution this dispatch staged by its operation identity: the shared fixture
        // accumulates purge executions from every test in the class.
        var execution = await executions.FirstOrDefaultAsync(
            query => query.Where(row => row.CanonicalName == (operation.Name ?? operation.CanonicalName)));
        Assert.NotNull(execution);
        Assert.NotNull(execution.ArgsJson);
        var args = JsonSerializer.Deserialize<PurgeOperationArgs>(execution.ArgsJson, SchemataJson.Default);
        Assert.NotNull(args);
        Assert.Equal("*", args.Filter);
        Assert.Equal("aip", args.Language);
        Assert.False(args.Force);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Purge_Force_Removes_All_SoftDeleted_Rows_And_Keeps_Live_Rows() {
        var doomed1 = await CreateTrashAsync($"purge-doomed-{Guid.NewGuid():n}");
        var doomed2 = await CreateTrashAsync($"purge-doomed-{Guid.NewGuid():n}");
        var spared = await CreateTrashAsync($"purge-spared-{Guid.NewGuid():n}");
        using var client = _factory.CreateClient();
        using var firstDelete = await client.DeleteAsync($"/v1/{doomed1}");
        using var secondDelete = await client.DeleteAsync($"/v1/{doomed2}");
        Assert.Equal(HttpStatusCode.OK, firstDelete.StatusCode);
        Assert.Equal(HttpStatusCode.OK, secondDelete.StatusCode);

        using var response = await client.PostAsJsonAsync(
            "/v1/trashes:purge", new PurgeResourceRequest<Trash> { Filter = "*", Language = "aip", Force = true });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var operation = Assert.IsType<Operation>(await response.Content.ReadFromJsonAsync<Operation>(SchemataJson.Default));
        var identity = Assert.IsType<string>(operation.Name ?? operation.CanonicalName);
        using var scope = _factory.Services.CreateScope();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var operations = scope.ServiceProvider.GetRequiredService<IOperationService>();
        var completed = await operations.WaitAsync(identity, deadline.Token);
        Assert.True(completed.Done);
        Assert.Null(completed.Error);

        var repository = scope.ServiceProvider.GetRequiredService<IRepository<Trash>>();
        var includeDeleted = new QueryOptions(IgnoreSoftDelete: true);
        Assert.Equal(0, await repository.LongCountAsync(
            query => query.Where(row => row.CanonicalName == doomed1 || row.CanonicalName == doomed2),
            deadline.Token, includeDeleted));
        var live = await repository.FirstOrDefaultAsync(
            query => query.Where(row => row.CanonicalName == spared), deadline.Token, includeDeleted);
        Assert.NotNull(live);
        Assert.Null(live.DeleteTime);
    }

    [Theory]
    [InlineData(ResourceDispatchMode.Default)]
    [InlineData(ResourceDispatchMode.RabbitMqAfter)]
    public async Task BuiltIn_Methods_Preserve_Conflict_Precondition_And_Purge_Staging_Across_Hosts(
        ResourceDispatchMode dispatchMode
    ) {
        var factory = new ResourceDispatchFactory(dispatchMode);
        await factory.RunAsync(async unusedToken => {
            using var client  = factory.CreateClient();

            using var created = await client.PostAsJsonAsync("/v1/trashes", new Trash { FullName = "remote-trash" });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var name = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString()!;

            using var undeleteLive = await client.PostAsync(
                $"/v1/{name}:undelete", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Conflict, undeleteLive.StatusCode);

            using var expungeLive = await client.PostAsync(
                $"/v1/{name}:expunge", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.PreconditionFailed, expungeLive.StatusCode);

            using var deleted = await client.DeleteAsync($"/v1/{name}");
            Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);

            using var restored = await client.PostAsync(
                $"/v1/{name}:undelete", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, restored.StatusCode);

            using var purge = await client.PostAsJsonAsync(
                "/v1/trashes:purge", new PurgeResourceRequest<Trash> { Filter = "*", Language = "aip", Force = false });
            Assert.Equal(HttpStatusCode.OK, purge.StatusCode);
            var op = await purge.Content.ReadFromJsonAsync<Operation>(SchemataJson.Default);
            Assert.NotNull(op);
            Assert.False(op.Done);

            using (var scope = factory.ExecutionServices.CreateScope()) {
                var executions = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
                var execution  = await executions.FirstOrDefaultAsync(
                    query => query.Where(row => row.CanonicalName == (op.Name ?? op.CanonicalName)));
                Assert.NotNull(execution);
            }

            if (factory.IsRemote) {
                Assert.NotEmpty(factory.Broker!.Requests);
            }
        });
    }

    private async Task<string> CreateTrashAsync(string fullName) {
        var response = await _factory.CreateClient().PostAsJsonAsync(
            "/v1/trashes", new Trash { FullName = fullName });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var name = body.GetProperty("name").GetString();
        Assert.NotNull(name);
        return name;
    }

    private async Task<Trash?> FindTrashAsync(string canonicalName) {
        using var scope = _factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<Trash>>();
        return await repository.FirstOrDefaultAsync(query => query.Where(row => row.CanonicalName == canonicalName));
    }
}
