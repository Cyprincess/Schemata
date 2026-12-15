using System;
using Grpc.AspNetCore.Server.Model;
using Grpc.Core;
using ProtoBuf.Meta;
using Schemata.Transport.Grpc.Proto;

namespace Schemata.Transport.Grpc;

/// <summary>Registers protobuf-net methods with the model used for server reflection.</summary>
public static class GrpcMethodProviderExtensions
{
    /// <summary>Publishes a unary RPC and its schema together on the mapped endpoint.</summary>
    public static void AddSchemataUnaryMethod<TService, TRequest, TResponse>(
        this ServiceMethodProviderContext<TService> context,
        RuntimeTypeModel                            model,
        Method<TRequest, TResponse>                  method,
        ReadOnlySpan<object>                        metadata,
        UnaryServerMethod<TService, TRequest, TResponse> invoker
    ) where TService : class where TRequest : class where TResponse : class {
        context.AddUnaryMethod(method, [..metadata, new MappedGrpcMethod(model, GrpcMethodSchema.From(method))], invoker);
    }
}
