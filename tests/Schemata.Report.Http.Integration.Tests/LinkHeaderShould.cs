using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using LinqToDB;
using Schemata.Entity.Repository;
using Schemata.Tests;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Report.Testing;
using static Schemata.Report.Testing.ReportLinkScenario;
using Schemata.Abstractions.Linking;
using Schemata.Transport.Http.Linking;
using Xunit;
using Grpc.Core;
using ProtoBuf;
using ProtoBuf.Meta;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Report.Skeleton.Entities;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Transport.Grpc;
using Schemata.Transport.Grpc.Proto;

namespace Schemata.Report.Http.Integration.Tests;

[Trait("Category", "Integration")]
public class LinkHeaderShould : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public LinkHeaderShould(WebAppFactory factory) { _factory = factory; }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Definition_Emits_Snapshot_List_And_Schedule_Links(bool linq) {
        using var native = linq ? new LinqToDbSchedulingDatabase() : null;
        await using var nativeFactory = native is null ? null : new WebAppFactory(native.Register);
        var factory = nativeFactory ?? _factory;
        using var client = factory.CreateClient();
        var name = await CreateAsync(client, true);

        var response = await client.GetAsync($"/v1/reports/{name}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var links     = Links(response);
        var snapshots = Assert.Single(links, link => link.Rel == "related"
                                                  && Target(link).EndsWith($"/v1/reports/{name}/snapshots"));
        Assert.EndsWith($"/v1/reports/{name}/snapshots", Target(snapshots));

        var schedule = Assert.Single(links, link => link.Rel == "related" && link.Title == "schedule");
        Assert.Contains("/v1/jobs", schedule.Target);
        var expected = await SeedScheduleDecoysAsync(factory, native, name);

        using var listed = await client.GetAsync(schedule.Target);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var jobs = (await listed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("jobs");
        Assert.Equal(expected, Assert.Single(jobs.EnumerateArray()).GetProperty("name").GetString());

    }

    [Fact]
    public async Task Non_Periodic_Definition_Has_No_Schedule_Link() {
        using var client = _factory.CreateClient();
        var name = await CreateAsync(client, false);

        var response = await client.GetAsync($"/v1/reports/{name}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var links = Links(response);
        Assert.DoesNotContain(links, link => link.Title == "schedule");
        Assert.DoesNotContain(links, link => link.Target.Contains("/v1/jobs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Snapshot_Emits_Definition_And_Row_Read_Links() {
        using var client = _factory.CreateClient();
        var report = await CreateAsync(client, false);

        var generated = await client.PostAsync("/v1/reports:generate",
            new StringContent($$"""{"name":"{{report}}","persist":true,"sync":true}""",
                              Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, generated.StatusCode);

        var listed = await client.GetFromJsonAsync<JsonElement>($"/v1/reports/{report}/snapshots");
        var snapshot = listed.GetProperty("snapshots")[0].GetProperty("name").GetString();
        Assert.NotNull(snapshot);

        var response = await client.GetAsync("/v1/" + snapshot);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var links      = Links(response);
        var definition = Assert.Single(links, link => link.Rel == "up");
        Assert.EndsWith($"/v1/reports/{report}", Target(definition));

        var rows = Assert.Single(links, link => link.Rel == "related" && link.Title == "rows");
        Assert.EndsWith($"/v1/{snapshot}:read", Target(rows));

        var read = await client.GetAsync(rows.Target);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(3, (await read.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("rows").GetArrayLength());

    }

    private static IReadOnlyList<WebLink> Links(HttpResponseMessage response) {
        var values = response.Headers.GetValues(LinkHeader.Name).ToList();
        Assert.Single(values);
        var links = LinkHeader.Parse(values[0], response.RequestMessage!.RequestUri);
        Assert.Equal(links.Count, links.Select(Key).Distinct().Count());
        return links;
    }

    private static string Key(WebLink link) => string.Join("|",
        link.Target, link.Rel, link.Anchor, link.Hreflangs is null ? string.Empty : string.Join(",", link.Hreflangs), link.Media, link.Title, link.TitleStar, link.Type,
        link.Extensions is null
            ? string.Empty
            : string.Join(";", link.Extensions.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                                              .Select(pair => pair.Key + "=" + pair.Value)));

    private static string Target(WebLink link) => Uri.UnescapeDataString(new Uri(link.Target).AbsoluteUri);
}
