using System;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json.Serialization.Metadata;

namespace Schemata.Dispatch;

/// <summary>Applies the shared request payload type restrictions to a JSON contract.</summary>
public static class RequestWireJson
{
    public static void ModifyTypeInfo(JsonTypeInfo info) {
        if (IsForbiddenPayloadType(info.Type)) {
            throw new NotSupportedException(
                $"Type '{info.Type.FullName}' is not permitted in default request dispatch payloads.");
        }

        if (info.Kind != JsonTypeInfoKind.Object) {
            return;
        }

        for (var i = info.Properties.Count - 1; i >= 0; i--) {
            var property = info.Properties[i];
            if (RequestContract.IsPrincipalMember(info.Type, property.AttributeProvider)) {
                info.Properties.RemoveAt(i);
                continue;
            }

            if (IsForbiddenPayloadType(property.PropertyType)) {
                throw new NotSupportedException(
                    $"Property '{property.Name}' of type '{property.PropertyType.FullName}' is not permitted in default request dispatch payloads.");
            }
        }
    }

    private static bool IsForbiddenPayloadType(Type type) {
        var candidate = Nullable.GetUnderlyingType(type) ?? type;
        return typeof(Type).IsAssignableFrom(candidate)
            || typeof(Delegate).IsAssignableFrom(candidate)
            || typeof(IServiceProvider).IsAssignableFrom(candidate)
            || typeof(MemberInfo).IsAssignableFrom(candidate)
            || typeof(Assembly).IsAssignableFrom(candidate)
            || typeof(ClaimsPrincipal).IsAssignableFrom(candidate);
    }
}
