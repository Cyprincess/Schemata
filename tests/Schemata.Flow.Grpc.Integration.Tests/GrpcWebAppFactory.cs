using Grpc.Net.Client;
using Schemata.Tests.FlowTransport;

namespace Schemata.Flow.Grpc.Integration.Tests;

internal static class GrpcWebAppFactory
{
    internal static GrpcChannel CreateGrpcChannel(this FlowWebAppFactory factory) {
        var client = factory.CreateClient(new() { BaseAddress = new("http://localhost") });
        return GrpcChannel.ForAddress(client.BaseAddress!, new() { HttpClient = client, DisposeHttpClient = true });
    }
}
