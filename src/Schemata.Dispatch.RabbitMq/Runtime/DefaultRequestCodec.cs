using System;
using System.IO;
using System.Security.Claims;
using System.Text.Json;
using Schemata.Abstractions;
using Schemata.Common;

namespace Schemata.Dispatch.RabbitMq.Runtime;

/// <summary>
///     Default open-generic request/response wire codec configured from <see cref="SchemataJson" />
///     without rewriting dictionary keys, stripping <see cref="IRequestPrincipal.Principal" /> from
///     JSON and binding it solely from the verified caller identity on decode.
/// </summary>
internal sealed class DefaultRequestCodec<TRequest, TResponse> : IRequestCodec<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private static readonly JsonSerializerOptions Options = SchemataJson.CreateWireOptions(RequestWireJson.ModifyTypeInfo);

    private static readonly JsonElement NullValue = JsonSerializer.SerializeToElement<object?>(null);

    public JsonElement EncodeRequest(TRequest request) {
        ArgumentNullException.ThrowIfNull(request);
        return JsonSerializer.SerializeToElement(request, Options);
    }

    public TRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        TRequest? decoded;
        try {
            decoded = body.Deserialize<TRequest>(Options);
        } catch (JsonException ex) {
            throw new InvalidDataException($"Failed to decode request '{typeof(TRequest).Name}'.", ex);
        }

        if (decoded is null) {
            throw new InvalidDataException($"Decoded request '{typeof(TRequest).Name}' cannot be null.");
        }

        if ((!typeof(TRequest).IsValueType || typeof(IRequestPrincipal).IsAssignableFrom(typeof(TRequest)))
         && decoded is IRequestPrincipal carrier) {
            carrier.Principal = principal;
            return (TRequest)carrier;
        }

        return decoded;
    }

    public JsonElement EncodeResponse(TResponse response) {
        if (typeof(TResponse) == typeof(Unit)) {
            return UnitResponseCodec.Encode();
        }

        if (response is null) {
            return NullValue;
        }

        return JsonSerializer.SerializeToElement(response, Options);
    }

    public TResponse DecodeResponse(JsonElement body) {
        if (typeof(TResponse) == typeof(Unit)) {
            return (TResponse)(object)UnitResponseCodec.Decode(body);
        }

        if (body.ValueKind == JsonValueKind.Null) {
            if (default(TResponse) is not null) {
                throw new InvalidDataException(
                    $"Cannot decode JSON null into non-nullable response type '{typeof(TResponse).Name}'.");
            }

            // Runtime-checked: default(TResponse) is null (reference type or Nullable<T>).
            return default!;
        }

        TResponse? decoded;
        try {
            decoded = body.Deserialize<TResponse>(Options);
        } catch (JsonException ex) {
            throw new InvalidDataException($"Failed to decode response '{typeof(TResponse).Name}'.", ex);
        }

        if (decoded is null && default(TResponse) is not null) {
            throw new InvalidDataException(
                $"Cannot decode null into non-nullable response type '{typeof(TResponse).Name}'.");
        }

        // Runtime-checked: either decoded is non-null or TResponse allows null.
        return decoded!;
    }
}
