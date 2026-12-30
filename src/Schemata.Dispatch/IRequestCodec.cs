using System.Security.Claims;
using System.Text.Json;

namespace Schemata.Dispatch;

/// <summary>
///     Domain-owned closed wire codec for a registered <see cref="RequestContract" />.
///     Domains register closed implementations to project polymorphism, nested caller identity,
///     or non-public response factories without referencing any transport package.
/// </summary>
public interface IRequestCodec<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    /// <summary>Projects <paramref name="request" /> into its transport-independent JSON body.</summary>
    JsonElement EncodeRequest(TRequest request);

    /// <summary>Reconstructs a request from <paramref name="body" /> and attaches only the verified <paramref name="principal" />.</summary>
    TRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal);

    /// <summary>Projects <paramref name="response" /> into its transport-independent JSON body.</summary>
    JsonElement EncodeResponse(TResponse response);

    /// <summary>Reconstructs the typed response from <paramref name="body" />.</summary>
    TResponse DecodeResponse(JsonElement body);
}
