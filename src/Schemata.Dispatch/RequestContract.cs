using System;
using System.IO;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Schemata.Dispatch;

/// <summary>Associates a stable message name with the closed request and response types.</summary>
public abstract class RequestContract
{
    private protected RequestContract(string name, Type request, Type response) {
        Name = name;
        Request = request;
        Response = response;
    }

    /// <summary>The stable name shared by senders and receivers.</summary>
    public string Name { get; }

    /// <summary>The type permitted when decoding the request payload.</summary>
    public Type Request { get; }

    /// <summary>The declared response type.</summary>
    public Type Response { get; }

    /// <summary>Identifies the payload member that implements <see cref="IRequestPrincipal.Principal" /> on the request type.</summary>
    public static bool IsPrincipalMember(Type requestType, ICustomAttributeProvider? member) {
        if (member is not PropertyInfo { PropertyType: var propertyType, SetMethod: { } setter }
         || propertyType != typeof(ClaimsPrincipal)
         || !typeof(IRequestPrincipal).IsAssignableFrom(requestType)) {
            return false;
        }

        if (requestType.IsInterface) {
            return setter.DeclaringType == typeof(IRequestPrincipal);
        }

        var map = requestType.GetInterfaceMap(typeof(IRequestPrincipal));
        var index = Array.FindIndex(map.InterfaceMethods, static method => method.Name == "set_" + nameof(IRequestPrincipal.Principal));
        return index >= 0 && map.TargetMethods[index].GetBaseDefinition().HasSameMetadataDefinitionAs(setter.GetBaseDefinition());
    }

    /// <summary>Encodes <paramref name="request" /> using the codec resolved from <paramref name="scope" />.</summary>
    public abstract JsonElement EncodeRequest(object request, IServiceProvider scope);

    /// <summary>Decodes <paramref name="body" /> using the codec resolved from <paramref name="scope" /> and binds only <paramref name="principal" />.</summary>
    public abstract object DecodeRequest(JsonElement body, ClaimsPrincipal? principal, IServiceProvider scope);

    /// <summary>Encodes <paramref name="response" /> using the codec resolved from <paramref name="scope" />.</summary>
    public abstract JsonElement EncodeResponse(object? response, IServiceProvider scope);

    /// <summary>Decodes <paramref name="body" /> into the declared response type using the codec resolved from <paramref name="scope" />.</summary>
    public abstract object? DecodeResponse(JsonElement body, IServiceProvider scope);

    /// <summary>Executes the decoded request against the pipeline in the supplied scope.</summary>
    public abstract Task<object?> InvokeAsync(object request, IServiceProvider scope, CancellationToken ct);
}

/// <inheritdoc />
public sealed class RequestContract<TRequest, TResponse>(string name) : RequestContract(name, typeof(TRequest), typeof(TResponse))
    where TRequest : IRequest<TResponse>
{
    /// <inheritdoc />
    public override JsonElement EncodeRequest(object request, IServiceProvider scope) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(scope);
        if (request is not TRequest typed) {
            throw new ArgumentException($"Expected request of type '{typeof(TRequest)}' for contract '{Name}'.", nameof(request));
        }

        var codec = scope.GetRequiredService<IRequestCodec<TRequest, TResponse>>();
        return codec.EncodeRequest(typed);
    }

    /// <inheritdoc />
    public override object DecodeRequest(JsonElement body, ClaimsPrincipal? principal, IServiceProvider scope) {
        ArgumentNullException.ThrowIfNull(scope);
        var codec   = scope.GetRequiredService<IRequestCodec<TRequest, TResponse>>();
        var decoded = codec.DecodeRequest(body, principal);
        if (decoded is null) {
            throw new InvalidDataException($"Decoded request for contract '{Name}' cannot be null.");
        }

        return decoded;
    }

    /// <inheritdoc />
    public override JsonElement EncodeResponse(object? response, IServiceProvider scope) {
        ArgumentNullException.ThrowIfNull(scope);
        var codec = scope.GetRequiredService<IRequestCodec<TRequest, TResponse>>();
        if (response is null) {
            if (default(TResponse) is not null) {
                throw new InvalidOperationException(
                    $"Request contract '{Name}' does not allow a null response for '{typeof(TResponse)}'.");
            }

            // Runtime-checked: default(TResponse) is null (reference type or Nullable<T>).
            return codec.EncodeResponse(default!);
        }

        if (response is not TResponse typed) {
            throw new ArgumentException($"Expected response of type '{typeof(TResponse)}' for contract '{Name}'.", nameof(response));
        }

        return codec.EncodeResponse(typed);
    }

    /// <inheritdoc />
    public override object? DecodeResponse(JsonElement body, IServiceProvider scope) {
        ArgumentNullException.ThrowIfNull(scope);
        var codec = scope.GetRequiredService<IRequestCodec<TRequest, TResponse>>();
        return codec.DecodeResponse(body);
    }

    /// <inheritdoc />
    public override async Task<object?> InvokeAsync(object request, IServiceProvider scope, CancellationToken ct) =>
        await scope.GetRequiredService<IRequestExecutor>().StartAsync<TRequest, TResponse>((TRequest)request, scope, ct);
}
