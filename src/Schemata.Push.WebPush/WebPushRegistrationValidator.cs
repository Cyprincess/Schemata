using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;
using Schemata.Abstractions.Exceptions;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.WebPush;

internal sealed class WebPushRegistrationValidator(IWebPushCredentials? externalCredentials = null) : IPushRegistrationValidator
{
    public void Validate(string key, PushBindingMaterial binding, IReadOnlyDictionary<string, string?>? metadata) {
        if (!TryAddress(binding.Address, out _)) throw Invalid("registration.binding.address");
        if (metadata is { Count: > 0 } && (metadata.Count != 1 || !metadata.TryGetValue(WebPushConstants.BrowserMetadata, out var browser)
         || string.IsNullOrWhiteSpace(browser))) {
            throw Invalid("metadata");
        }
        if (externalCredentials is not null && binding.Credentials is (null or { Count: 0 })) return;
        if (ReadCredentials(binding) is not { } keys || binding.Credentials?.Count != 2) throw Invalid("registration.binding.credentials");

        try {
            if (Base64UrlEncoder.DecodeBytes(keys.AuthSecret).Length != WebPushEncryption.AuthSecretLength) {
                throw Invalid("registration.binding.credentials");
            }
            using var keyPoint = WebPushEncryption.ImportPublicKey(Base64UrlEncoder.DecodeBytes(keys.PublicKey));
        } catch (Exception e) when (e is FormatException or ArgumentException or CryptographicException) {
            throw Invalid("registration.binding.credentials");
        }
    }

    internal static bool TryAddress(string address, [NotNullWhen(true)] out Uri? endpoint) =>
        Uri.TryCreate(address, UriKind.Absolute, out endpoint)
        && string.Equals(endpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && endpoint.Host.Length > 0 && endpoint.UserInfo.Length == 0 && endpoint.Fragment.Length == 0;

    internal static WebPushCredentials? ReadCredentials(PushBindingMaterial binding) =>
        binding.Credentials is { } keys
        && keys.TryGetValue(WebPushConstants.PublicKey, out var publicKey) && !string.IsNullOrWhiteSpace(publicKey)
        && keys.TryGetValue(WebPushConstants.AuthSecret, out var auth) && !string.IsNullOrWhiteSpace(auth)
            ? new(publicKey, auth)
            : null;

    private static InvalidArgumentException Invalid(string field) =>
        new(args: new Dictionary<string, string?> { ["field"] = field });
}
