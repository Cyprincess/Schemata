using System;
using System.Collections.Generic;
using System.Linq;
using Google.Protobuf.Reflection;
using Microsoft.AspNetCore.Routing;
using ProtoBuf.Meta;
using Schemata.Transport.Grpc.Proto;

namespace Schemata.Transport.Grpc;

internal sealed record MappedGrpcMethod(RuntimeTypeModel Model, GrpcMethodSchema Schema);

internal sealed class MappedGrpcServiceDescriptorContributor(EndpointDataSource endpoints) : IGrpcServiceDescriptorContributor
{
    public IReadOnlyList<ServiceDescriptor> GetServiceDescriptors(IServiceProvider serviceProvider) =>
        endpoints.Endpoints.Select(endpoint => endpoint.Metadata.GetMetadata<MappedGrpcMethod>())
                 .OfType<MappedGrpcMethod>()
                 .GroupBy(method => method.Model, method => method.Schema)
                 .SelectMany(group => GrpcSchema.Build(group.Key, group.Distinct()))
                 .ToArray();
}
