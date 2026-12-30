using System;
using System.IO;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch;

namespace Schemata.Resource.Skeleton.Commands;

/// <summary>
///     Carries the registered verb and addressed target through the resource pipeline. The inner
///     <typeparamref name="TRequest" /> remains the method's own command and keeps its handler pipeline.
/// </summary>
/// <typeparam name="TEntity">The resource entity type the method belongs to.</typeparam>
/// <typeparam name="TRequest">The method's request DTO type.</typeparam>
/// <typeparam name="TResponse">The method's response type.</typeparam>
/// <param name="Verb">The verb in lowerCamelCase as declared by the method's transport surface.</param>
/// <param name="Name">Instance canonical name; <see langword="null" /> for collection-scoped methods.</param>
/// <param name="Request">The method's request payload.</param>
/// <param name="Principal">The authenticated caller, or <see langword="null" /> for anonymous calls.</param>
/// <param name="Parent">The canonical parent of a nested collection target; <see langword="null" /> for root collections and instance targets.</param>
public sealed record ResourceMethodRequest<TEntity, TRequest, TResponse>(
    string           Verb,
    string?          Name,
    TRequest         Request,
    ClaimsPrincipal? Principal,
    string?          Parent = null
) : ICommand<TResponse>, IRequestPrincipal, IResourceDispatchEnvelope
    where TEntity : class, ICanonicalName
    where TRequest : class, IRequest<TResponse>
    where TResponse : class
{
    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; } = Principal;

    /// <inheritdoc />
    [JsonIgnore]
    public ResourceDispatchExecution? Dispatch { get; set; }

    /// <summary>
    ///     Runs the original business pipeline on the envelope's execution side. A failure after the
    ///     handler starts leaves unknown completion unless the handler already returned successfully.
    /// </summary>
    /// <param name="executor">The execution-side request executor.</param>
    /// <param name="parent">The outer request's advice context.</param>
    /// <param name="key">The handler registration key, or <see langword="null" /> for an unkeyed handler.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The business pipeline's response.</returns>
    public Task<TResponse> DispatchInnerAsync(IRequestExecutor executor, AdviceContext parent, object? key, CancellationToken ct) {
        var execution = Dispatch;
        return executor.ExecuteAsync<TRequest, TResponse>(Request, parent, key, execution is null ? null : Observe(execution), ct, execution);

        static RequestHandlerBoundary<TRequest, TResponse> Observe(ResourceDispatchExecution execution) =>
            async (handler, request, ctx, token) => {
                var result = await handler.HandleAsync(request, ctx, token);
                execution.MarkCommitted();
                return result;
            };
    }
}

/// <summary>Projects mounted method envelopes without carrying caller identity or dispatch state.</summary>
public static class ResourceMethodWireJson
{
    public static JsonElement Encode<TEntity, TRequest, TResponse>(
        ResourceMethodRequest<TEntity, TRequest, TResponse> request, JsonSerializerOptions options, Action<string> validateVerb
    )
        where TEntity : class, ICanonicalName
        where TRequest : class, IRequest<TResponse>
        where TResponse : class {
        validateVerb(request.Verb);
        var inner = JsonSerializer.SerializeToElement(request.Request, options);
        return JsonSerializer.SerializeToElement(new Envelope(request.Verb, request.Name, request.Parent, inner), options);
    }

    public static ResourceMethodRequest<TEntity, TRequest, TResponse> Decode<TEntity, TRequest, TResponse>(
        JsonElement body, ClaimsPrincipal? principal, JsonSerializerOptions options, Action<string> validateVerb
    )
        where TEntity : class, ICanonicalName
        where TRequest : class, IRequest<TResponse>
        where TResponse : class {
        try {
            var wire = body.Deserialize<Envelope>(options);
            if (wire is null || string.IsNullOrWhiteSpace(wire.Verb)
             || wire.Request.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) {
                throw new InvalidDataException($"Invalid custom method envelope for '{typeof(TEntity).Name}'.");
            }

            validateVerb(wire.Verb);
            var inner = wire.Request.Deserialize<TRequest>(options)
                ?? throw new InvalidDataException($"Missing custom method request '{typeof(TRequest).Name}'.");
            if (inner is IRequestPrincipal addressed) {
                addressed.Principal = principal;
            }

            return new(wire.Verb, wire.Name, inner, principal, wire.Parent);
        } catch (JsonException ex) {
            throw new InvalidDataException($"Failed to decode custom method request for '{typeof(TEntity).Name}'.", ex);
        }
    }

    private sealed record Envelope(string? Verb, string? Name, string? Parent, JsonElement Request);
}

