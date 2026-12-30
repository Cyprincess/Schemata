using System;
using System.Collections.Frozen;
using Schemata.Push.CloudEvents.Http;
using Xunit;

namespace Schemata.Push.CloudEvents.Tests;

[Trait("Layer", "Unit")]
public sealed class HttpCloudEventProjectionShould
{
    [Theory]
    [InlineData("x://billing/orders")]
    [InlineData("x:/billing/orders")]
    [InlineData("ex:billing/orders")]
    [InlineData("billing+v1://billing/orders")]
    public void Preserve_Scheme_Qualified_Identifiers_In_Binary_Http(string identifier) {
        var source = identifier + "#draft";
        var value = CloudEventFixtures.Event with {
            Source = source,
            Attributes = [new("dataschema", CloudAttributeKind.Uri, identifier + "?version=1%23stable")],
        };
        var factory = new HttpCloudEventRequest(new JsonCloudEventFormat());
        var target = new CloudEventsHttpDestination(new Uri("https://receiver.example.test/orders"), CloudEventMode.Binary, FrozenSet<string>.Empty);
        using var post = factory.Create(target, value);
        Assert.Equal(source, Assert.Single(post.Headers.GetValues("ce-source")));
        Assert.Equal(identifier + "?version=1%2523stable", Assert.Single(post.Headers.GetValues("ce-dataschema")));

        var error = Assert.Throws<CloudEventFormatException>(() => {
            using var denied = factory.Create(target with { Address = new Uri("billing+v1://billing/orders") }, value);
        });
        Assert.Equal("cloudevents.invalid_destination", error.Reason);
    }
}
