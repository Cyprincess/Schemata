using Microsoft.IdentityModel.Tokens;

namespace Schemata.Authorization.Foundation.Services;

internal static class LocalKeyCryptoProviders
{
    // Cached signature providers can retain key handles beyond their owner's operation.
    internal static CryptoProviderFactory Create() => new() { CacheSignatureProviders = false };
}
