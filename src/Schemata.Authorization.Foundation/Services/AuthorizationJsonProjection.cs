using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Schemata.Authorization.Foundation.Services;

internal sealed record PushedAuthorizationContent(JsonElement Json);

/// <summary>Projects JSON content once using the response-producing host's options.</summary>
public sealed class AuthorizationJsonProjection(IOptions<JsonOptions> options)
{
    internal JsonElement Project(object data, bool userInfo) => data switch {
        JsonElement element => element,
        _ when userInfo => JsonSerializer.SerializeToElement(data),
        _ => JsonSerializer.SerializeToElement(data, options.Value.JsonSerializerOptions),
    };
}
