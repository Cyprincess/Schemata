using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using ProtoBuf.Grpc.Configuration;
using ProtoBuf.Meta;
using Schemata.Abstractions.Entities;
using Schemata.Common;
using Schemata.Resource.Grpc.Runtime;

namespace Schemata.Resource.Grpc.Integration.Tests.Fixtures;

internal static class ResourceTestClients
{
    private static readonly ConditionalWeakTable<RuntimeTypeModel, ClientFactory> Factories = new();
    private static readonly ServiceBinder Binder = new ResourceClientBinder();

    public static ClientFactory Create(IServiceProvider services) {
        var runtime = services.GetRequiredService<ResourceGrpcModel>().Model;
        return Factories.GetValue(runtime, static model =>
            ClientFactory.Create(BinderConfiguration.Create([ProtoBufMarshallerFactory.Create(model)], Binder)));
    }

    private sealed class ResourceClientBinder : ServiceBinder
    {
        private const string AsyncSuffix = "Async";

        public override bool IsServiceContract(Type contractType, out string? name) {
            name = IsResourceContract(contractType)
                ? GrpcResourceNaming.ServiceFullName(contractType.GetGenericArguments()[0])
                : null;
            return name is not null;
        }

        public override bool IsOperationContract(MethodInfo method, out string? name) {
            if (method.DeclaringType is { } contract && IsResourceContract(contract)
             && method.Name.EndsWith(AsyncSuffix, StringComparison.Ordinal)
             && Enum.TryParse<Operations>(method.Name.AsSpan(0, method.Name.Length - AsyncSuffix.Length), out var operation)) {
                var descriptor = ResourceNameDescriptor.ForType(contract.GetGenericArguments()[0]);
                name = GrpcResourceNaming.MethodName(descriptor, operation);
                return true;
            }

            name = null;
            return false;
        }

        private static bool IsResourceContract(Type type) {
            return type.IsConstructedGenericType && type.GetGenericTypeDefinition() == typeof(IResourceService<,,,>);
        }
    }
}
