using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Tests.FlowTransport;
using Schemata.Abstractions.Linking;
using Schemata.Transport.Http.Linking;
using Xunit;

namespace Schemata.Flow.Http.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class LinkHeaderShould(FlowWebAppFactory http, ParticipantWebAppFactory participant) : IClassFixture<FlowWebAppFactory>, IClassFixture<ParticipantWebAppFactory>
{
    [Fact]
    public async Task Process_Token_And_Transition_Expose_Relation_Links() {
        var (process, token, transition) = await FlowLinkSeed.SeedAsync(http.Services);

        using var client = http.CreateClient();
        var processResponse = await client.GetAsync($"/v1/processes/{process}");
        Assert.Equal(HttpStatusCode.OK, processResponse.StatusCode);
        var processLinks = Links(processResponse);
        Assert.Single(processLinks, link => link.Rel == "self");
        Assert.Single(processLinks, link => link.Rel == "canonical");
        var tokens = Assert.Single(processLinks, link => link.Rel == "related" && link.Title == "Tokens");
        var transitions = Assert.Single(processLinks, link => link.Rel == "related" && link.Title == "Transitions");
        Assert.EndsWith($"/v1/processes/{process}/tokens", tokens.Target);
        Assert.EndsWith($"/v1/processes/{process}/transitions", transitions.Target);
        var tokenPage = await client.GetFromJsonAsync<JsonElement>(tokens.Target);
        var transitionPage = await client.GetFromJsonAsync<JsonElement>(transitions.Target);
        Assert.Equal($"processes/{process}/tokens/{token}",
            Assert.Single(tokenPage.GetProperty("tokens").EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal($"processes/{process}/transitions/{transition}",
            Assert.Single(transitionPage.GetProperty("transitions").EnumerateArray()).GetProperty("name").GetString());
        Assert.Contains(processLinks, link => link.Rel == "related" && link.Target.Contains("/v1/processes:definitions?definitionName=link-definition&definitionVersion=one", StringComparison.Ordinal));
        Assert.DoesNotContain(processLinks, link => link.Target.Contains("catch", StringComparison.OrdinalIgnoreCase));

        var tokenResponse = await client.GetAsync($"/v1/processes/{process}/tokens/{token}");
        Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);
        var tokenLinks = Links(tokenResponse);
        var parent     = Assert.Single(tokenLinks, link => link.Rel == "up");
        Assert.EndsWith($"/v1/processes/{process}", parent.Target);
        Assert.EndsWith($"/v1/processes/{process}", Assert.Single(tokenLinks, link => link.Title == "process").Target);
        Assert.EndsWith($"/v1/processes/{process}/tokens/{token}", Assert.Single(tokenLinks, link => link.Title == "spawner").Target);

        var transitionResponse = await client.GetAsync($"/v1/processes/{process}/transitions/{transition}");
        Assert.Equal(HttpStatusCode.OK, transitionResponse.StatusCode);
        var transitionLinks = Links(transitionResponse);
        Assert.EndsWith($"/v1/processes/{process}", Assert.Single(transitionLinks, link => link.Rel == "up").Target);
        Assert.EndsWith($"/v1/processes/{process}", Assert.Single(transitionLinks, link => link.Title == "process").Target);
        Assert.EndsWith($"/v1/processes/{process}/tokens/{token}",
                        Assert.Single(transitionLinks, link => link.Rel == "related" && link.Title == "token").Target);
    }

    [Fact]
    public async Task Definitions_List_Emits_Self() {
        var response = await http.CreateClient().GetAsync("/v1/processes:definitions");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var self = Assert.Single(Links(response), link => link.Rel == "self");
        Assert.EndsWith("/v1/processes:definitions", self.Target);
    }

    [Fact]
    public async Task Unauthenticated_And_Unauthorized_Requests_Have_No_Link_Header() {
        var unauthenticated = await participant.CreateClient().GetAsync("/v1/processes");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.False(unauthenticated.Headers.Contains(LinkHeader.Name));

        var (process, _, _) = await FlowLinkSeed.SeedAsync(participant.Services);
        var client          = participant.CreateClient();
        client.DefaultRequestHeaders.Add("X-Subject", "users/without-grant");
        var forbidden = await client.GetAsync($"/v1/processes/{process}");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.False(forbidden.Headers.Contains(LinkHeader.Name));
    }

    private static IReadOnlyList<WebLink> Links(HttpResponseMessage response) {
        Assert.True(response.Headers.TryGetValues(LinkHeader.Name, out var values), "The response carries no Link header.");
        return LinkHeader.Parse(string.Join(", ", values), response.RequestMessage!.RequestUri);
    }
}
