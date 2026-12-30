using System;
using System.Text.Json;
using Schemata.Push.Skeleton;
using Xunit;

namespace Schemata.Push.CloudEvents.Tests;

public sealed class CloudEventProjectionShould
{
    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("model/json; charset=utf-8")]
    [InlineData("Application/Vnd.Order+Json; charset=utf-8")]
    public void Project_Json_Subtypes_Without_Rounding_Numbers(string mediaType) {
        var content = PushContent.FromBytes(PushConstants.Content.Json, mediaType, "9007199254740993"u8);
        var endpoint = new PushEndpoint(CloudEventsConstants.Provider, "orders", Guid.NewGuid());
        var value = new CloudEventProjection().Project(new PushDelivery("d1", "order-22", endpoint, content, null,
            PushOptions.Default, "orders/22", new TopicTarget("orders.paid"), "/billing", DateTimeOffset.UnixEpoch));
        using var json = JsonDocument.Parse(new JsonCloudEventFormat().Encode(value));
        Assert.Equal(9007199254740993L, json.RootElement.GetProperty("data").GetInt64());
        Assert.Equal(mediaType, json.RootElement.GetProperty("datacontenttype").GetString());
        Assert.Equal("orders/22", json.RootElement.GetProperty("subject").GetString());
    }

}
