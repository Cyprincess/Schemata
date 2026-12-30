using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Schemata.Push.StandardWebhooks.Tests;

public sealed class StandardWebhookVerificationShould
{
    private const string Challenge = "0njH7N3kV5eXPB+/eh+eoA2Ahvz2JgNp0iC/BLOl6yM=";
    private const string V1        = "v1,2WoO4Z1kjgoudcvk4PX/8LDD6FNJDEUHMtYqZpNx/FA=";
    private const string V2a       = "v2a,t0RDFhzk7OtVzgvMsjuXnodSWuby2BVX+zPqw2/ksUk=";

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Match_The_Two_Primary_WEV_Vectors() {
        var rawPub = Convert.FromBase64String(WebhookVectors.PublicKey);

        using var key = StandardWebhookHmacKey.FromEncodedSecret("old", WebhookVectors.Secret);
        Assert.Equal(V1, "v1," + Convert.ToBase64String((await key.ChallengeMacAsync(Challenge, CancellationToken.None)).Span));
        Assert.Equal(V2a, StandardWebhookChallenge.ForPublicKey(rawPub, WebhookVectors.EndpointId, Challenge));

        using var response = new HttpResponseMessage(HttpStatusCode.NoContent);
        response.Headers.Add("webhook-challenge-response", V2a);
        Assert.True(StandardWebhookChallenge.Matches(response, [V1, V2a]));
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData(204, V1, V1)]
    [InlineData(204, V1 + " " + V2a, null)]
    [InlineData(204, V1 + ", " + V1, null)]
    [InlineData(204, Challenge, null)]
    [InlineData(204, "v2a,2WoO4Z1kjgoudcvk4PX/8LDD6FNJDEUHMtYqZpNx/FA=", null)]
    [InlineData(204, null, null)]
    [InlineData(302, V1, null)]
    public void Reject_Ambiguous_Challenge_Response(int status, string? first, string? duplicate) {
        using var response = new HttpResponseMessage((HttpStatusCode)status);
        if (first is not null) response.Headers.TryAddWithoutValidation("webhook-challenge-response", first);
        if (duplicate is not null) response.Headers.TryAddWithoutValidation("webhook-challenge-response", duplicate);
        Assert.False(StandardWebhookChallenge.Matches(response, [V1]));
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Reject_An_Old_Challenge_Response_From_The_Same_Key() {
        using var key = StandardWebhookHmacKey.FromEncodedSecret("current", WebhookVectors.Secret);
        var current = await key.ChallengeMacAsync(Convert.ToBase64String(new byte[32]), CancellationToken.None);
        using var response = new HttpResponseMessage(HttpStatusCode.NoContent);
        response.Headers.Add("webhook-challenge-response", V1);
        Assert.False(StandardWebhookChallenge.Matches(response, ["v1," + Convert.ToBase64String(current.Span)]));
    }

}
