using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Schemata.Abstractions.Linking;
using Schemata.Tests.SchedulingTransport;
using Schemata.Transport.Http.Linking;
using Xunit;

namespace Schemata.Scheduling.Http.Integration.Tests;

public sealed class PackageLinkShould
{
    [Fact]
    public async Task Execution_Collection_Uses_The_Execution_Package() {
        using var baseline = new SchedulingLinkFactory();
        using var factory = baseline.WithWebHostBuilder(builder => builder.UseSetting("PackagedResources", "true"));
        await SchedulingLinkSeed.SeedPackagedAsync(factory.Services);
        using var client = factory.CreateClient();

        using var job = await client.GetAsync("/v1/jobs-api/jobs/owner");
        var link = Related(job, "executions");
        Assert.Equal("/v1/executions-api/operations?filter=job=\"jobs/owner\"",
            Uri.UnescapeDataString(new Uri(link.Target).PathAndQuery));

        using var response = await client.GetAsync(link.Target);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var operation = Assert.Single(body.RootElement.GetProperty("operations").EnumerateArray());
        Assert.Equal("operations/linked", operation.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Job_Back_Link_Uses_The_Job_Package() {
        using var baseline = new SchedulingLinkFactory();
        using var factory = baseline.WithWebHostBuilder(builder => builder.UseSetting("PackagedResources", "true"));
        await SchedulingLinkSeed.SeedPackagedAsync(factory.Services);
        using var client = factory.CreateClient();

        using var execution = await client.GetAsync("/v1/executions-api/operations/linked");
        var link = Related(execution, "job");
        Assert.Equal("/v1/jobs-api/jobs/owner", new Uri(link.Target).PathAndQuery);

        using var response = await client.GetAsync(link.Target);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("jobs/owner", body.RootElement.GetProperty("name").GetString());
    }

    private static WebLink Related(HttpResponseMessage response, string title) {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var links = LinkHeader.Parse(string.Join(", ", response.Headers.GetValues(LinkHeader.Name)), response.RequestMessage!.RequestUri);
        return Assert.Single(links, link => link.Rel == "related" && link.Title == title);
    }
}
