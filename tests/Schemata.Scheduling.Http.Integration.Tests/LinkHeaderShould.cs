using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Linking;
using Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;
using Schemata.Tests;
using Schemata.Tests.SchedulingTransport;
using Schemata.Transport.Http.Linking;
using Xunit;

namespace Schemata.Scheduling.Http.Integration.Tests;

public sealed class LinkHeaderShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Job_And_Execution_Expose_Relation_Links(bool linq) {
        using var native = linq ? new LinqToDbSchedulingDatabase() : null;
        using var factory = new SchedulingLinkFactory(native);
        var job       = SchedulingLinkSeed.Job();
        job.Subject = job.CanonicalName;
        var execution = SchedulingLinkSeed.Execution(job);
        await SchedulingLinkSeed.SeedRelationAsync(factory.Services, native, job, execution);

        using var client = factory.CreateClient();

        using var jobResponse = await client.GetAsync($"/v1/jobs/{job.Name}");
        Assert.Equal(HttpStatusCode.OK, jobResponse.StatusCode);
        var jobLinks = Links(jobResponse);
        Assert.Single(jobLinks, link => link.Rel == "self");
        var executions = Assert.Single(jobLinks, link => link.Rel == "related" && link.Title == "executions");
        Assert.Contains("/v1/operations", executions.Target);
        var filter = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(executions.Target).Query);
        Assert.Equal($"job=\"{job.CanonicalName}\"", filter["filter"].ToString());
        Assert.EndsWith($"/v1/{job.CanonicalName}", Assert.Single(jobLinks, link => link.Title == "subject").Target);
        using var pageResponse = await client.GetAsync(executions.Target);
        Assert.Equal(HttpStatusCode.OK, pageResponse.StatusCode);
        using var page = JsonDocument.Parse(await pageResponse.Content.ReadAsStringAsync());
        Assert.Equal(execution.CanonicalName, Assert.Single(page.RootElement.GetProperty("operations").EnumerateArray()).GetProperty("name").GetString());

        using var executionResponse = await client.GetAsync($"/v1/operations/{execution.Name}");
        Assert.Equal(HttpStatusCode.OK, executionResponse.StatusCode);
        var executionLinks = Links(executionResponse);
        Assert.Single(executionLinks, link => link.Rel == "self");
        var owner = Assert.Single(executionLinks, link => link.Rel == "related" && link.Title == "job");
        Assert.EndsWith($"/v1/{job.CanonicalName}", owner.Target);
        Assert.EndsWith($"/v1/{job.Subject}", Assert.Single(executionLinks, link => link.Title == "subject").Target);
    }

    [Fact]
    public async Task Missing_Job_Has_No_Link_Header() {
        using var factory = new SchedulingLinkFactory();
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/v1/jobs/missing-link-target");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.False(response.Headers.Contains(LinkHeader.Name));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("unregistered/subject")]
    public async Task Missing_Or_Unregistered_Subject_Emits_No_Subject_Link(string? subject) {
        using var factory = new SchedulingLinkFactory();
        var job = SchedulingLinkSeed.Job();
        job.Subject = subject;
        job.ArgsJson = "jobs/decoy";
        job.Variables = new() { ["subject"] = "jobs/decoy", ["tenant"] = "tenants/decoy" };
        var execution = SchedulingLinkSeed.Execution(job);
        execution.Output = JsonSerializer.Serialize("jobs/decoy");
        execution.MessageContext = new() { ["subject"] = "jobs/decoy" };
        using (var scope = factory.Services.CreateScope()) {
            var database = scope.ServiceProvider.GetRequiredService<SchedulingDbContext>();
            database.SchemataJobs.Add(job);
            database.SchemataJobExecutions.Add(execution);
            await database.SaveChangesAsync();
        }
        var client = factory.CreateClient();
        using var jobResponse = await client.GetAsync($"/v1/{job.CanonicalName}");
        Assert.Equal(HttpStatusCode.OK, jobResponse.StatusCode);
        Assert.DoesNotContain(Links(jobResponse), link => link.Title == "subject");
        using var response = await client.GetAsync($"/v1/{execution.CanonicalName}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(Links(response), link => link.Title == "subject");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var metadata = json.RootElement.GetProperty("metadata");
        if (subject is null) {
            Assert.True(!metadata.TryGetProperty("subject", out var value) || value.ValueKind == JsonValueKind.Null);
        } else {
            Assert.Equal(subject, metadata.GetProperty("subject").GetString());
        }
    }

    [Fact]
    public async Task Nested_Executions_And_An_Independent_Subject_Are_Reachable_Through_Http() {
        using var baseline = new SchedulingLinkFactory();
        using var factory = baseline.WithWebHostBuilder(builder => builder.UseSetting("NestedExecutions", "true"));
        var (owner, related, subject) = await SchedulingLinkSeed.SeedNestedAsync(factory.Services);

        using var http = factory.CreateClient();
        using var jobResponse = await http.GetAsync($"/v1/{owner.CanonicalName}");
        Assert.Equal(HttpStatusCode.OK, jobResponse.StatusCode);
        var httpLinks = Links(jobResponse);
        var nestedPath = $"/v1/{owner.CanonicalName}/executions";
        var httpList = Assert.Single(httpLinks, link => link.Target.EndsWith(nestedPath, StringComparison.Ordinal));
        using var executions = await http.GetAsync(httpList.Target);
        Assert.Equal(HttpStatusCode.OK, executions.StatusCode);
        using var page = JsonDocument.Parse(await executions.Content.ReadAsStringAsync());
        var only = Assert.Single(page.RootElement.GetProperty("executions").EnumerateArray());
        Assert.Equal(related.CanonicalName, only.GetProperty("name").GetString());
        using var subjectResponse = await http.GetAsync(Assert.Single(httpLinks, link => link.Title == "subject").Target);
        Assert.Equal(HttpStatusCode.OK, subjectResponse.StatusCode);
        using var subjectBody = JsonDocument.Parse(await subjectResponse.Content.ReadAsStringAsync());
        Assert.Equal(subject.CanonicalName, subjectBody.RootElement.GetProperty("name").GetString());
    }

    private static IReadOnlyList<WebLink> Links(HttpResponseMessage response) {
        Assert.True(response.Headers.TryGetValues(LinkHeader.Name, out var values), "The response carries no Link header.");
        return LinkHeader.Parse(string.Join(", ", values), response.RequestMessage!.RequestUri);
    }
}
