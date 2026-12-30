namespace Schemata.Push.CloudEvents.Tests;

internal static class CloudEventFixtures
{
    public static CloudEvent Event => new(
        "e1",
        "/orders",
        "example.paid",
        [],
        new CloudData.Json("{\"n\":1}"u8.ToArray()));
}
