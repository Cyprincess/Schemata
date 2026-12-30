#nullable enable

using System;
using System.IO;
using System.Security.Claims;
using System.Text.Json;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Common.Json;
using Schemata.Dispatch;
using Schemata.Resource.Skeleton.Commands;

namespace Schemata.Resource.Foundation;

internal static class ResourceWireJson
{
    public static readonly JsonSerializerOptions Options = SchemataJson.CreateWireOptions(
        RequestWireJson.ModifyTypeInfo,
        RawJsonConverter.UseStringProperty);

    public static readonly JsonElement NullValue = ParseStatic("null");

    internal static T Deserialize<T>(JsonElement body, string errorMessage) {
        T? decoded;
        try {
            decoded = body.Deserialize<T>(Options);
        } catch (JsonException ex) {
            throw new InvalidDataException(errorMessage, ex);
        }

        return decoded ?? throw new InvalidDataException(errorMessage);
    }

    internal static JsonElement EncodeResponseValue<TResponse>(TResponse response) {
        return response is null
            ? NullValue
            : JsonSerializer.SerializeToElement(response, Options);
    }

    internal static TResponse DecodeResponseValue<TResponse>(JsonElement body) {
        if (body.ValueKind == JsonValueKind.Null) {
            if (default(TResponse) is not null) {
                throw new InvalidDataException(
                    $"Cannot decode null into non-nullable response '{typeof(TResponse).Name}'.");
            }

            // Runtime-checked: default(TResponse) is null (reference type or Nullable<T>).
            return default!;
        }

        TResponse? decoded;
        try {
            decoded = body.Deserialize<TResponse>(Options);
        } catch (JsonException ex) {
            throw new InvalidDataException($"Failed to decode resource response '{typeof(TResponse).Name}'.", ex);
        }

        if (decoded is null && default(TResponse) is not null) {
            throw new InvalidDataException(
                $"Cannot decode null into non-nullable response '{typeof(TResponse).Name}'.");
        }

        // Runtime-checked: either decoded is non-null or TResponse allows null.
        return decoded!;
    }

    private static JsonElement ParseStatic(string json) {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}

internal abstract class ResourceRequestCodecBase<TRequest, TResponse> : IRequestCodec<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public JsonElement EncodeRequest(TRequest request) {
        ArgumentNullException.ThrowIfNull(request);
        return JsonSerializer.SerializeToElement(request, ResourceWireJson.Options);
    }

    public abstract TRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal);

    public JsonElement EncodeResponse(TResponse response) => ResourceWireJson.EncodeResponseValue(response);

    public TResponse DecodeResponse(JsonElement body) => ResourceWireJson.DecodeResponseValue<TResponse>(body);
}

internal sealed class GetResourceQueryRequestCodec<TEntity, TDetail>
    : ResourceRequestCodecBase<GetResourceQueryRequest<TEntity, TDetail>, GetResultBase<TDetail>>
    where TEntity : class, ICanonicalName
    where TDetail : class, ICanonicalName
{
    public override GetResourceQueryRequest<TEntity, TDetail> DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = ResourceWireJson.Deserialize<WireGet>(body, $"Failed to decode GetResourceQueryRequest for '{typeof(TEntity).Name}'.");
        return wire.Request is null
            ? throw new InvalidDataException($"GetResourceQueryRequest for '{typeof(TEntity).Name}' requires a request.")
            : new(wire.Request, principal);
    }

    private sealed record WireGet(GetRequest? Request);
}

internal sealed class ListResourceQueryRequestCodec<TEntity, TSummary>
    : ResourceRequestCodecBase<ListResourceQueryRequest<TEntity, TSummary>, ListResultBase<TEntity, TSummary>>
    where TEntity : class, ICanonicalName
    where TSummary : class, ICanonicalName
{
    public override ListResourceQueryRequest<TEntity, TSummary> DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = ResourceWireJson.Deserialize<WireList>(body, $"Failed to decode ListResourceQueryRequest for '{typeof(TEntity).Name}'.");
        return wire.Request is null
            ? throw new InvalidDataException($"ListResourceQueryRequest for '{typeof(TEntity).Name}' requires a request.")
            : new(wire.Request, principal);
    }

    private sealed record WireList(ListRequest? Request);
}

internal sealed class CreateResourceRequestCodec<TEntity, TRequest, TDetail>
    : ResourceRequestCodecBase<CreateResourceRequest<TEntity, TRequest, TDetail>, CreateResultBase<TDetail>>
    where TEntity : class, ICanonicalName
    where TRequest : class, ICanonicalName
    where TDetail : class, ICanonicalName
{
    public override CreateResourceRequest<TEntity, TRequest, TDetail> DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = ResourceWireJson.Deserialize<WireCreate>(body, $"Failed to decode CreateResourceRequest for '{typeof(TEntity).Name}'.");
        if (wire.Request is null) {
            throw new InvalidDataException($"CreateResourceRequest for '{typeof(TEntity).Name}' requires a request.");
        }

        if (wire.Request is IRequestPrincipal inner) {
            inner.Principal = principal;
        }

        return new(wire.Request, principal) { Dispatch = null };
    }

    private sealed record WireCreate(TRequest? Request);
}

internal sealed class UpdateResourceRequestCodec<TEntity, TRequest, TDetail>
    : ResourceRequestCodecBase<UpdateResourceRequest<TEntity, TRequest, TDetail>, UpdateResultBase<TDetail>>
    where TEntity : class, ICanonicalName
    where TRequest : class, ICanonicalName
    where TDetail : class, ICanonicalName
{
    public override UpdateResourceRequest<TEntity, TRequest, TDetail> DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = ResourceWireJson.Deserialize<WireUpdate>(body, $"Failed to decode UpdateResourceRequest for '{typeof(TEntity).Name}'.");
        if (wire.Request is null || wire.Name is null) {
            throw new InvalidDataException($"UpdateResourceRequest for '{typeof(TEntity).Name}' requires a name and request.");
        }

        if (wire.Request is IRequestPrincipal inner) {
            inner.Principal = principal;
        }

        return new(wire.Name, wire.Request, principal) { Dispatch = null };
    }

    private sealed record WireUpdate(string? Name, TRequest? Request);
}

internal sealed class DeleteResourceRequestCodec<TEntity, TDetail>
    : ResourceRequestCodecBase<DeleteResourceRequest<TEntity, TDetail>, DeleteResultBase<TDetail>>
    where TEntity : class, ICanonicalName
    where TDetail : class, ICanonicalName
{
    public override DeleteResourceRequest<TEntity, TDetail> DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = ResourceWireJson.Deserialize<WireDelete>(body, $"Failed to decode DeleteResourceRequest for '{typeof(TEntity).Name}'.");
        return wire.Name is null
            ? throw new InvalidDataException($"DeleteResourceRequest for '{typeof(TEntity).Name}' requires a name.")
            : new(wire.Name, wire.Etag, principal, wire.AllowMissing);
    }

    private sealed record WireDelete(string? Name, string? Etag, bool AllowMissing);
}

/// <summary>
///     Closed codec for <see cref="ResourceMethodRequest{TEntity,TRequest,TResponse}" /> envelopes.
///     Projects only <c>Verb</c>, <c>Name</c>, <c>Parent</c>, and <c>Request</c>; excludes both outer
///     and inner <see cref="IRequestPrincipal" /> identity and <see cref="IResourceDispatchEnvelope.Dispatch" />;
///     validates <c>Verb</c> against <see cref="ResourceMethodBinding" />;
///     and binds both identity layers strictly from the verified caller.
/// </summary>
internal sealed class ResourceMethodRequestCodec<TEntity, TRequest, TResponse>(IServiceProvider services)
    : IRequestCodec<ResourceMethodRequest<TEntity, TRequest, TResponse>, TResponse>
    where TEntity : class, ICanonicalName
    where TRequest : class, IRequest<TResponse>
    where TResponse : class
{
    public JsonElement EncodeRequest(ResourceMethodRequest<TEntity, TRequest, TResponse> request) =>
        ResourceMethodWireJson.Encode(request, ResourceWireJson.Options, EnsureVerbAllowed);

    public ResourceMethodRequest<TEntity, TRequest, TResponse> DecodeRequest(JsonElement body, ClaimsPrincipal? principal) =>
        ResourceMethodWireJson.Decode<TEntity, TRequest, TResponse>(body, principal, ResourceWireJson.Options, EnsureVerbAllowed);

    public JsonElement EncodeResponse(TResponse response) =>
        ResourceWireJson.EncodeResponseValue(response);

    public TResponse DecodeResponse(JsonElement body) =>
        ResourceWireJson.DecodeResponseValue<TResponse>(body);

    private void EnsureVerbAllowed(string verb) {
        if (ResourceMethodBinding.TryResolve<TEntity, TRequest, TResponse>(services, verb, out _)) {
            return;
        }

        throw new InvalidDataException(
            $"Custom method verb '{verb}' is not registered for resource '{typeof(TEntity).Name}' and request '{typeof(TRequest).Name}'.");
    }
}
