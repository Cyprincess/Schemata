using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Schemata.Dispatch.Advisors;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Flow.Skeleton.Models;
using Schemata.Tests.FlowTransport;
using Schemata.Transport.Http.Linking;
using Xunit;
using ListProcessDefinitionsQuery = Schemata.Flow.Foundation.Commands.ListProcessDefinitionsQuery;

namespace Schemata.Flow.Http.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class ProcessDefinitionFilterShould(FlowWebAppFactory fixture) : IClassFixture<FlowWebAppFactory>
{
    [Fact]
    public async Task Http_Filters_Ordinally_And_Replays_Process_Definitions_Link() {
        var name = await FlowTransportDefinitions.Register(fixture.Services);
        var client = fixture.CreateClient();
        Assert.Equal(new[] { $"definitions/{name}/versions/one", $"definitions/{name}/versions/two" },
            await HttpNames(client, $"/v1/processes:definitions?definitionName={name}"));
        var expected = new[] { $"definitions/{name}/versions/two" };
        Assert.Equal(expected, await HttpNames(client, $"/v1/processes:definitions?definitionName={name}&definitionVersion=two"));
        Assert.Empty(await HttpNames(client, $"/v1/processes:definitions?definitionName={name.ToUpperInvariant()}"));
        Assert.Empty(await HttpNames(client, $"/v1/processes:definitions?definitionName={name}&definitionVersion=TWO"));
        var versionOnly = await HttpNames(client, "/v1/processes:definitions?definitionVersion=two");
        Assert.Contains($"definitions/{name}/versions/two", versionOnly);
        Assert.Contains($"definitions/{name}-other/versions/two", versionOnly);
        Assert.DoesNotContain(versionOnly, value => value.EndsWith("/one", StringComparison.Ordinal));
        Assert.Contains(expected[0], await HttpNames(client, "/v1/processes:definitions"));
        var response = await client.GetAsync($"/v1/processes/{name}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var links = LinkHeader.Parse(string.Join(", ", response.Headers.GetValues(LinkHeader.Name)), response.RequestMessage!.RequestUri);
        var link = Assert.Single(links, value => value.Title == "definitions");
        Assert.Contains("definitionName=" + name, link.Target);
        Assert.Contains("definitionVersion=two", link.Target);
        Assert.Equal(expected, await HttpNames(client, link.Target));
        Assert.DoesNotContain(links, value => value.Target.Contains("/definitions/", StringComparison.Ordinal)
            || value.Title is "parent" or "children" || value.Target.Contains("catch", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Return_The_Complete_Advised_Graph_As_Json(bool filtered) {
        var advisor = new FlowTransportDefinitions.CatalogueAdvisor();
        var factory = new FlowWebAppFactory(FlowDispatchMode.Default, clientConfigure: services =>
            services.AddSingleton<IRequestPipelineAdvisor<ListProcessDefinitionsQuery, IReadOnlyList<ProcessDefinitionInfo>>>(advisor));
        await factory.RunAsync(async ct => {
            await FlowTransportDefinitions.RegisterCatalogueAsync(factory.Services);
            var direct = await FlowTransportDefinitions.QueryCatalogueAsync(factory.Services, ct);
            Assert.Equal(1, advisor.Count);
            var json = factory.Services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
            var expected = JsonSerializer.SerializeToElement(direct, json);

            using var client = factory.CreateClient();
            var target = filtered
                ? "/v1/processes:definitions?definitionName=labelled-catalogue&definitionVersion=2"
                : "/v1/processes:definitions";
            using var response = await client.GetAsync(target, ct);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            Assert.Equal(2, advisor.Count);
            var versions = payload.RootElement.GetProperty("versions");
            var definition = Assert.Single(versions.EnumerateArray());
            Assert.Equal("definitions/labelled-catalogue/versions/2", definition.GetProperty("name").GetString());
            Assert.Equal("2", definition.GetProperty("version").GetString());
            Assert.Equal("Reviewed: Order review", definition.GetProperty("display_name").GetString());
            Assert.Equal("Review the order.", definition.GetProperty("description").GetString());
            Assert.Equal("Révision", definition.GetProperty("display_names").GetProperty("fr").GetString());
            Assert.Equal("Examiner la commande.", definition.GetProperty("descriptions").GetProperty("fr").GetString());

            var ordered = definition.GetProperty("elements").EnumerateArray().ToArray();
            Assert.Equal([
                ("Begin", "StartEvent"), ("Review", "UserTask"), ("AwaitReview", "EventBasedGateway"),
                ("CatchApproval", "FlowEvent"), ("ReviewApproved", "FlowEvent"), ("Archival", "EventSubProcess"),
                ("BeginArchive", "StartEvent"), ("Archive", "NoneTask"), ("EndArchive", "EndEvent"), ("Done", "EndEvent"),
            ], ordered.Select(element => (Text(element, "name"), Text(element, "kind"))));
            var elements = ordered.ToDictionary(element => Text(element, "name")!, StringComparer.Ordinal);
            var begin = elements["Begin"];
            Assert.Equal(("StartEvent", "start", "Begin review", "Start processing", "Début", "Commencer la révision."),
                (Text(begin, "kind"), Text(begin, "position"), Text(begin, "display_name"), Text(begin, "description"),
                    Localized(begin, "display_names"), Localized(begin, "descriptions")));
            var review = elements["Review"];
            Assert.Equal(("UserTask", "standard", "Review", "Review the data.", "Contrôle", "Contrôler les données."),
                (Text(review, "kind"), Text(review, "loop"), Text(review, "display_name"), Text(review, "description"),
                    Localized(review, "display_names"), Localized(review, "descriptions")));
            Assert.Equal("EventBasedGateway", Text(elements["AwaitReview"], "kind"));
            var caught = elements["CatchApproval"];
            Assert.Equal(("intermediate-catch", "Approval", "Message", "Attente"),
                (Text(caught, "position"), Text(caught, "trigger"), Text(caught, "trigger_kind"), Localized(caught, "display_names")));
            var boundary = elements["ReviewApproved"];
            Assert.Equal(("boundary", "Review", "Approval", "Message", false),
                (Text(boundary, "position"), Text(boundary, "attached_to"), Text(boundary, "trigger"), Text(boundary, "trigger_kind"),
                    boundary.GetProperty("interrupting").GetBoolean()));
            Assert.Equal("EventSubProcess", Text(elements["Archival"], "kind"));
            Assert.True(elements["Archival"].GetProperty("triggered_by_event").GetBoolean());
            Assert.Equal(("start", "Approval", "Message"), (Text(elements["BeginArchive"], "position"),
                Text(elements["BeginArchive"], "trigger"), Text(elements["BeginArchive"], "trigger_kind")));
            Assert.Equal("NoneTask", Text(elements["Archive"], "kind"));
            Assert.Equal("end", Text(elements["EndArchive"], "position"));
            Assert.All(new[] { "BeginArchive", "Archive", "EndArchive" }, name => Assert.Equal("Archival", Text(elements[name], "scope")));
            Assert.Equal("end", Text(elements["Done"], "position"));
            Assert.True(elements["Done"].GetProperty("is_terminate").GetBoolean());

            var flows = definition.GetProperty("flows").EnumerateArray().ToArray();
            Assert.Equal([
                ("Begin", "Review", false, true), ("Review", "AwaitReview", true, false),
                ("AwaitReview", "CatchApproval", false, false), ("CatchApproval", "Archival", false, false),
                ("ReviewApproved", "Done", false, false), ("Archival", "Done", false, false),
                ("BeginArchive", "Archive", false, false), ("Archive", "EndArchive", false, false),
            ], flows.Select(flow => (Text(flow, "source"), Text(flow, "target"),
                flow.GetProperty("is_default").GetBoolean(), flow.GetProperty("is_conditional").GetBoolean())));
            var openReview = flows[0];
            Assert.Equal(("Open review", "Move into review.", "Ouvrir", "Passer au contrôle."),
                (Text(openReview, "display_name"), Text(openReview, "description"),
                    Localized(openReview, "display_names"), Localized(openReview, "descriptions")));
            var approval = Assert.Single(definition.GetProperty("messages").EnumerateArray());
            Assert.Equal(("Approval", "Approval", "Review approval.", "Accord", "Accorder la révision."),
                (Text(approval, "name"), Text(approval, "display_name"), Text(approval, "description"),
                    Localized(approval, "display_names"), Localized(approval, "descriptions")));
            Assert.True(JsonElement.DeepEquals(expected, versions), $"Expected: {expected}{Environment.NewLine}Actual: {versions}");
        });
    }

    private static string? Text(JsonElement element, string key) => element.GetProperty(key).GetString();

    private static string? Localized(JsonElement element, string map) => Text(element.GetProperty(map), "fr");

    private static async Task<string[]> HttpNames(HttpClient client, string target, CancellationToken ct = default) {
        using var response = await client.GetAsync(target, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return json.RootElement.GetProperty("versions").EnumerateArray()
            .Select(row => row.GetProperty("name").GetString()!).OrderBy(value => value, StringComparer.Ordinal).ToArray();
    }

    [Theory]
    [InlineData(FlowDispatchMode.Default)]
    [InlineData(FlowDispatchMode.RabbitMqAfter)]
    public async Task Paginate_Processes_Filter_Definitions_And_Deliver_String_Payloads(FlowDispatchMode mode) {
        var observed = new ConcurrentQueue<FlowTransportDefinitions.CatchObservation>();
        var factory = new FlowWebAppFactory(mode, workerConfigure: services => FlowTransportDefinitions.ConfigureCatch(services, observed));
        await factory.RunAsync(async ct => {
            const string defName = FlowTransportDefinitions.CatchDefinition;
            await FlowTransportDefinitions.RegisterCatchAsync(factory, ct);

            using var httpClient = factory.CreateClient();
            Assert.Equal(
                [$"definitions/{defName}/versions/one", $"definitions/{defName}/versions/two"],
                await HttpNames(httpClient, $"/v1/processes:definitions?definitionName={defName}", ct));

            var httpProcessNames = new List<string>();
            for (var i = 0; i < 3; i++) {
                using var started = await httpClient.PostAsync(
                    "/v1/processes:start",
                    new StringContent($$"""{"definition_name":"{{defName}}","definition_version":"two"}""", Encoding.UTF8, "application/json"), ct);
                Assert.Equal(HttpStatusCode.OK, started.StatusCode);
                using var doc = JsonDocument.Parse(await started.Content.ReadAsStringAsync(ct));
                var procName  = doc.RootElement.GetProperty("name").GetString()!;
                httpProcessNames.Add(procName);

                using var advance = await httpClient.PostAsync(
                    $"/v1/{procName}:complete",
                    new StringContent("{}", Encoding.UTF8, "application/json"), ct);
                Assert.True(advance.StatusCode == HttpStatusCode.OK, $"complete failed ({advance.StatusCode}): {await advance.Content.ReadAsStringAsync(ct)}");
            }

            // Verify HTTP query pagination (page_size=2 -> next_page_token -> remaining 1).
            var httpCollected = new List<string>();
            string? httpToken = null;
            var httpPages     = 0;
            do {
                var url = httpToken is null
                    ? "/v1/processes?page_size=2"
                    : $"/v1/processes?page_size=2&page_token={Uri.EscapeDataString(httpToken)}";
                using var pageResp = await httpClient.GetAsync(url, ct);
                Assert.Equal(HttpStatusCode.OK, pageResp.StatusCode);
                using var pageDoc = JsonDocument.Parse(await pageResp.Content.ReadAsStringAsync(ct));
                httpCollected.AddRange(pageDoc.RootElement.GetProperty("processes").EnumerateArray()
                    .Select(e => e.GetProperty("name").GetString()!));
                httpToken = pageDoc.RootElement.TryGetProperty("next_page_token", out var tok) && tok.ValueKind == JsonValueKind.String
                    ? tok.GetString()
                    : null;
                httpPages++;
            } while (!string.IsNullOrEmpty(httpToken));

            Assert.Equal(2, httpPages);
            Assert.Equal(httpProcessNames.OrderBy(n => n, StringComparer.Ordinal),
                httpCollected.OrderBy(n => n, StringComparer.Ordinal));

            // Correlate message on first process using the HTTP Resource string DTO.
            using (var correlate = await httpClient.PostAsync(
                $"/v1/{httpProcessNames[0]}:correlate",
                new StringContent("""{"message_name":"AcceptMsg","payload":"{\"count\":3}"}""", Encoding.UTF8, "application/json"), ct)) {
                Assert.Equal(HttpStatusCode.OK, correlate.StatusCode);
                using var snapshot = JsonDocument.Parse(await correlate.Content.ReadAsStringAsync(ct));
                var process = snapshot.RootElement.GetProperty("process");
                Assert.Equal(httpProcessNames[0], process.GetProperty("name").GetString());
                Assert.Equal("Completed", process.GetProperty("state").GetString());
            }
            Assert.True(observed.TryDequeue(out var message));
            Assert.Empty(observed);
            Assert.Equal(httpProcessNames[0], message.Process);
            Assert.Equal("AcceptMsg", message.Trigger);
            Assert.Equal(3, Assert.IsType<FlowTransportDefinitions.CatchCountPayload>(message.Payload).Count);

            // Broadcast signal to the remaining two waiting processes using the HTTP Resource string DTO.
            using (var signal = await httpClient.PostAsync(
                "/v1/processes:signal",
                new StringContent("""{"signal_name":"AcceptSig","payload":"{\"count\":11}"}""", Encoding.UTF8, "application/json"), ct)) {
                Assert.Equal(HttpStatusCode.OK, signal.StatusCode);
            }

            var deliveries = observed.ToArray();
            Assert.Equal(httpProcessNames.Skip(1).Order(StringComparer.Ordinal),
                deliveries.Select(delivery => delivery.Process).Order(StringComparer.Ordinal));
            Assert.All(deliveries, delivery => {
                Assert.Equal("AcceptSig", delivery.Trigger);
                Assert.Equal(11, Assert.IsType<FlowTransportDefinitions.CatchCountPayload>(delivery.Payload).Count);
            });

            if (factory.Broker is { } broker) {
                var requests = broker.Requests;
                Assert.NotEmpty(requests);
                foreach (var request in requests) {
                    Assert.Equal(request.DeliveryTag, await broker.WaitForAckAsync(request.DeliveryTag, BrokerPair.Timeout, ct));
                }
            }
        });
    }
}
