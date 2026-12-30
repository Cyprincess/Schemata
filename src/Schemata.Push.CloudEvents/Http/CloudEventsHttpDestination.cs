using System;
using System.Collections.Generic;

namespace Schemata.Push.CloudEvents.Http;

/// <summary>HTTP content mode selected by the destination registration.</summary>
public enum CloudEventMode
{
    /// <summary>Attributes in HTTP headers and event data in the body.</summary>
    Binary,

    /// <summary>The full event envelope in the JSON request body.</summary>
    Structured,
}

/// <summary>Authorized HTTP address, encoding mode and extension allowlist.</summary>
public record CloudEventsHttpDestination(Uri Address, CloudEventMode Mode, IReadOnlySet<string> AllowedExtensions)
    : CloudEventsDestination(AllowedExtensions)
{
    public override string Binding => CloudEventsConstants.Bindings.Http;

    internal static bool IsValidAddress(Uri? address) =>
        address is { IsAbsoluteUri: true, UserInfo.Length: 0, Fragment.Length: 0 }
        && address.Scheme == Uri.UriSchemeHttps && !string.IsNullOrWhiteSpace(address.DnsSafeHost);

    internal static CloudEventMode ReadMode(IReadOnlyDictionary<string, string?> metadata) =>
        metadata.TryGetValue(CloudEventsConstants.RegistrationMode, out var mode) ? mode switch {
            "binary" => CloudEventMode.Binary,
            "structured" => CloudEventMode.Structured,
            _ => throw new CloudEventFormatException("cloudevents.invalid_http_mode"),
        } : CloudEventMode.Structured;
}
