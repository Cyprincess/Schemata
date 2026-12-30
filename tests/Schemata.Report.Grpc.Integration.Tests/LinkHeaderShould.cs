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

namespace Schemata.Report.Grpc.Integration.Tests;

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

        var expected = await SeedScheduleDecoysAsync(factory, native, name);

        using var channel = factory.CreateGrpcChannel();
        var model = RuntimeTypeModel.Create();
        model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
        foreach (var type in new[] { typeof(GetRequest), typeof(SchemataReport), typeof(ListRequest),
                                     typeof(SchemataJob), typeof(ListResultBase<SchemataJob, SchemataJob>) }) {
            SchemataProtoModelConfigurator.ConfigureType(model, type);
        }
        var read = new Method<GetRequest, SchemataReport>(MethodType.Unary, GrpcResourceNaming.ServiceFullName(typeof(SchemataReport)),
            "GetReport", GrpcMarshallers.Create<GetRequest>(model), GrpcMarshallers.Create<SchemataReport>(model));
        var list = new Method<ListRequest, ListResultBase<SchemataJob, SchemataJob>>(MethodType.Unary,
            GrpcResourceNaming.ServiceFullName(typeof(SchemataJob)), "ListJobs",
            GrpcMarshallers.Create<ListRequest>(model), GrpcMarshallers.Create<ListResultBase<SchemataJob, SchemataJob>>(model));
        var invoker = channel.CreateCallInvoker();
        using var report = invoker.AsyncUnaryCall(read, null, new(), new GetRequest { CanonicalName = $"reports/{name}" });
        Assert.Equal($"reports/{name}", (await report.ResponseAsync).CanonicalName);
        var rpcLink = Assert.Single(LinkHeader.Parse(report.GetTrailers().Single(entry => entry.Key == "link").Value),
            link => link.Title == "schedule");
        Assert.Equal(list.FullName, rpcLink.Target);
        using var page = invoker.AsyncUnaryCall(list, null, new(), new ListRequest { Filter = rpcLink.Extensions!["filter"] });
        Assert.Equal(expected, Assert.Single((await page.ResponseAsync).Entities!).CanonicalName);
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

        using var channel = _factory.CreateGrpcChannel();
        var model = RuntimeTypeModel.Create();
        model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(GetRequest));
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(SchemataReportSnapshot));
        var descriptor = ResourceNameDescriptor.ForType<SchemataReportSnapshot>();
        var service = GrpcResourceNaming.ServiceFullName(typeof(SchemataReportSnapshot));
        var method = new Method<GetRequest, SchemataReportSnapshot>(MethodType.Unary, service,
            GrpcResourceNaming.MethodName(descriptor, Operations.Get), GrpcMarshallers.Create<GetRequest>(model),
            GrpcMarshallers.Create<SchemataReportSnapshot>(model));
        using var call = channel.CreateCallInvoker().AsyncUnaryCall(method, null, new(), new GetRequest { CanonicalName = snapshot });
        Assert.Equal(snapshot, (await call.ResponseAsync).CanonicalName);
        var rpcLinks = LinkHeader.Parse(call.GetTrailers().Single(entry => entry.Key == "link").Value);
        var httpLinks = Links(response);
        Assert.Equal(httpLinks.Select(link => link.Rel).OrderBy(value => value), rpcLinks.Select(link => link.Rel).OrderBy(value => value));
        var rpcRows = Assert.Single(rpcLinks, link => link.Title == "rows");
        Assert.Equal($"/{service}/{GrpcResourceNaming.CustomMethodName(descriptor, "read")}", rpcRows.Target);
        Assert.Equal(snapshot, rpcRows.Extensions!["name"]);
        Assert.Equal($"reports/{report}", Assert.Single(rpcLinks, link => link.Rel == "up").Extensions!["name"]);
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
