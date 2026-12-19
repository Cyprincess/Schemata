using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using Schemata.Abstractions.Json;

namespace Schemata.Common.Json;

/// <summary>
///     JSON type info resolver that scans the application domain for types
///     decorated with <see cref="PolymorphicAttribute" /> and configures
///     <see cref="JsonPolymorphismOptions" /> on base types with discriminator
///     property <c>"@type"</c>. Unknown discriminators fail serialization.
/// </summary>
/// <remarks>
///     The singleton captures a published type snapshot through <see cref="AppDomainTypeCache.CaptureTypes" />.
///     Assemblies must be available for discovery when the resolver is created. Later loads do not
///     reconfigure the resolver.
/// </remarks>
public class PolymorphicTypeResolver : DefaultJsonTypeInfoResolver
{
    private const string TypeDiscriminator = "@type";

    private static readonly object InstanceLock = new();
    private static PolymorphicTypeResolver? _instance;

    private readonly Dictionary<RuntimeTypeHandle, List<JsonDerivedType>> _types = [];

    private PolymorphicTypeResolver(IEnumerable<Type> snapshot) {
        foreach (var type in snapshot) {
            if (type.GetCustomAttribute<PolymorphicAttribute>() is not { } attribute) {
                continue;
            }

            var handle = attribute.BaseType.TypeHandle;
            if (!_types.TryGetValue(handle, out var types)) {
                types          = [];
                _types[handle] = types;
            }

            types.Add(attribute.Name is not null ? new(type, attribute.Name) : new(type));
        }
    }

    /// <summary>
    ///     Singleton instance registered by <see cref="SchemataJson" /> and the Core JSON serializer feature.
    /// </summary>
    public static PolymorphicTypeResolver Instance {
        get {
            if (Volatile.Read(ref _instance) is { } current) {
                return current;
            }

            // Discovery can run assembly-loader callbacks. Wait for its snapshot before taking the singleton lock.
            var snapshot = AppDomainTypeCache.CaptureTypes();
            lock (InstanceLock) {
                if (_instance is { } published) {
                    return published;
                }

                var resolver = new PolymorphicTypeResolver(snapshot);
                Volatile.Write(ref _instance, resolver);
                return resolver;
            }
        }
    }

    public override JsonTypeInfo GetTypeInfo(Type type, JsonSerializerOptions options) {
        var info = base.GetTypeInfo(type, options);

        if (!_types.TryGetValue(info.Type.TypeHandle, out var children)) {
            return info;
        }

        info.PolymorphismOptions = new() {
            TypeDiscriminatorPropertyName        = TypeDiscriminator,
            IgnoreUnrecognizedTypeDiscriminators = true,
            UnknownDerivedTypeHandling           = JsonUnknownDerivedTypeHandling.FailSerialization,
        };
        foreach (var child in children) {
            info.PolymorphismOptions.DerivedTypes.Add(child);
        }

        return info;
    }
}
