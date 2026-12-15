using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Serialization;
using Humanizer;
using ProtoBuf;
using ProtoBuf.Meta;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Messaging.Skeleton;

namespace Schemata.Transport.Grpc.Proto;

/// <summary>
///     Configures a <see cref="RuntimeTypeModel" /> with the Schemata wire conventions:
///     property names are resolved through <see cref="ResourceWireNameRules" /> and emitted
///     in snake-case via <see cref="InflectorExtensions.Underscore" />.
/// </summary>
public static class SchemataProtoModelConfigurator
{
    /// <summary>
    ///     Registers <paramref name="type" /> on <paramref name="model" /> with trait-aware
    ///     field names. Idempotent across already-configured and cyclic type graphs. Returns
    ///     <see langword="false" /> when the type cannot be added (e.g. open generic).
    /// </summary>
    /// <remarks>
    ///     <see cref="IRequestPrincipal" /> envelopes are modeled explicitly so properties marked
    ///     <see cref="JsonIgnoreAttribute" /> with <see cref="JsonIgnoreCondition.Always" /> cannot
    ///     be added by protobuf-net's default inference. Other types retain protobuf-net's default
    ///     behavior. Dictionary properties with a scalar key are registered as proto3 maps
    ///     (<see cref="ValueMember.IsMap" />), so duplicate keys resolve last-wins. A
    ///     <see langword="null" /> map value is written as a key-only entry on the wire; proto3
    ///     readers materialize it as an empty string.
    /// </remarks>
    public static bool ConfigureType(RuntimeTypeModel model, Type? type) {
        lock (model) {
            return ConfigureType(model, type, []);
        }
    }

    private static bool ConfigureType(RuntimeTypeModel model, Type? type, HashSet<Type> configuring) {
        if (type is null) {
            return false;
        }

        if (type is { IsGenericType: true, IsConstructedGenericType: false }) {
            return false;
        }

        if (!configuring.Add(type)) {
            return true;
        }

        if (model.IsDefined(type)) {
            configuring.Remove(type);
            return true;
        }

        try {
            var properties = AppDomainTypeCache.GetWritableProperties(type)
                .OrderBy(static p => GetInheritanceDepth(GetIntroducingDeclaringType(p)))
                .ThenBy(static p => p.MetadataToken)
                .ToList();
            var applyDefaultBehaviour = !typeof(IRequestPrincipal).IsAssignableFrom(type);

            MetaType meta;
            try {
                meta = model.Add(type, applyDefaultBehaviour);
            } catch (ArgumentException) when (model.IsDefined(type)) {
                return true;
            }

            var existingFields = meta.GetFields();
            var definedNames = new HashSet<string>(StringComparer.Ordinal);
            var usedNumbers  = new HashSet<int>();
            foreach (var existing in existingFields) {
                usedNumbers.Add(existing.FieldNumber);
                if (existing.Member?.Name is { } memberName) {
                    definedNames.Add(memberName);
                }

                definedNames.Add(existing.Name);
            }

            var candidates = new List<(PropertyInfo Property, string WireName, int? ExplicitTag)>(properties.Count);
            foreach (var property in properties) {
                if (IsAlwaysIgnored(property)) {
                    continue;
                }

                var resolved = ResourceWireNameRules.ResolveWireName(type, property.Name);
                if (resolved is null) {
                    continue;
                }

                var explicitTag = property.GetCustomAttribute<ProtoMemberAttribute>() is { Tag: > 0 } attr
                    ? attr.Tag
                    : (int?)null;
                if (explicitTag is { } tag) {
                    usedNumbers.Add(tag);
                }

                candidates.Add((property, resolved, explicitTag));
            }

            foreach (var (property, resolved, explicitTag) in candidates) {
                if (explicitTag is not { } tag || definedNames.Contains(property.Name)) {
                    continue;
                }

                AddPropertyField(model, meta, property, resolved, tag, configuring);
                definedNames.Add(property.Name);
            }

            var number = 1;
            foreach (var (property, resolved, explicitTag) in candidates) {
                if (explicitTag.HasValue || definedNames.Contains(property.Name)) {
                    continue;
                }

                while (!usedNumbers.Add(number)) {
                    number++;
                }

                AddPropertyField(model, meta, property, resolved, number, configuring);
                definedNames.Add(property.Name);
            }

            return true;
        } finally {
            configuring.Remove(type);
        }
    }

    private static void AddPropertyField(
        RuntimeTypeModel model,
        MetaType         meta,
        PropertyInfo     property,
        string           resolved,
        int              fieldNumber,
        HashSet<Type>    configuring
    ) {
        var underlying = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        ConfigureDependencies(model, underlying, configuring);

        var field = meta.AddField(fieldNumber, property.Name);
        field.Name = resolved.Underscore();

        var key = GetDictionaryKeyType(property.PropertyType);
        if (key is not null && IsScalarMapKey(key)) {
            field.IsMap = true;
        }
    }

    private static Type? GetIntroducingDeclaringType(PropertyInfo property) {
        var accessor = property.GetMethod ?? property.SetMethod;
        return accessor?.GetBaseDefinition().DeclaringType ?? property.DeclaringType;
    }

    private static int GetInheritanceDepth(Type? type) {
        var depth = 0;
        for (var current = type; current is not null; current = current.BaseType) {
            depth++;
        }

        return depth;
    }

    private static bool IsAlwaysIgnored(PropertyInfo property) {
        return property.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition == JsonIgnoreCondition.Always;
    }

    private static void ConfigureDependencies(RuntimeTypeModel model, Type underlying, HashSet<Type> configuring) {
        if (underlying.IsGenericType) {
            foreach (var argument in underlying.GetGenericArguments()) {
                if (argument.IsClass && argument != typeof(string)) {
                    ConfigureType(model, argument, configuring);
                }
            }
        }

        if (underlying.IsClass && underlying != typeof(string) && !underlying.IsArray && !IsNativeContainer(underlying)) {
            ConfigureType(model, underlying, configuring);
        }
    }

    private static bool IsNativeContainer(Type type) {
        if (!type.IsGenericType) {
            return false;
        }

        var definition = type.GetGenericTypeDefinition();
        return definition == typeof(IDictionary<,>)
            || definition == typeof(IEnumerable<>)
            || type.GetInterfaces().Any(i => i.IsGenericType && (i.GetGenericTypeDefinition() == typeof(IDictionary<,>)
                                                               || i.GetGenericTypeDefinition() == typeof(IEnumerable<>)));
    }

    private static Type? GetDictionaryKeyType(Type type) {
        var dictionary = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IDictionary<,>)
            ? type
            : type.GetInterfaces()
                  .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDictionary<,>));
        return dictionary?.GetGenericArguments()[0];
    }

    private static bool IsScalarMapKey(Type type) {
        return type == typeof(string)
            || type == typeof(bool)
            || type == typeof(sbyte)
            || type == typeof(byte)
            || type == typeof(short)
            || type == typeof(ushort)
            || type == typeof(int)
            || type == typeof(uint)
            || type == typeof(long)
            || type == typeof(ulong)
            || type == typeof(char);
    }

    /// <summary>
    ///     Registers <see cref="ListResultBase{TEntity,TSummary}" /> for the given identity
    ///     and item on <paramref name="model" />.
    /// </summary>
    public static void ConfigureListResultType(RuntimeTypeModel model, Type identity, Type item) {
        var response = typeof(ListResultBase<,>).MakeGenericType(identity, item);
        ConfigureType(model, response);
    }

    /// <summary>
    ///     Registers each item type and its <see cref="ListResultBase{TEntity,TSummary}" />
    ///     wrapper on <paramref name="model" />.
    /// </summary>
    public static void ConfigureListTypes(RuntimeTypeModel model, IEnumerable<(Type Identity, Type Item)> listTypes) {
        foreach (var (identity, item) in listTypes) {
            ConfigureType(model, item);
            ConfigureListResultType(model, identity, item);
        }
    }

}
