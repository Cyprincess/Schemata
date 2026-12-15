using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;

namespace Schemata.Authorization.Foundation.Advisors;

/// <summary>Advertises JWE algorithms accepted by the ID-token response protector.</summary>
public sealed class AdviceDiscoveryIdTokenEncryption(IOptions<SchemataAuthorizationOptions> options) : IDiscoveryAdvisor
{
    public const int DefaultOrder = AdviceDiscoveryBase.DefaultOrder + 1_500_000;

    public int Order => DefaultOrder;

    public Task<AdviseResult> AdviseAsync(AdviceContext ctx, DiscoveryContext discovery, CancellationToken ct = default) {
        if (!discovery.RequireOpenIdMetadata) {
            return Task.FromResult(AdviseResult.Continue);
        }

        discovery.Document ??= new();
        var algorithms = options.Value.SupportedIdTokenEncryptionAlgorithms;
        var methods    = options.Value.SupportedIdTokenEncryptionMethods;
        if (algorithms.Count > 0) {
            discovery.Document.IdTokenEncryptionAlgValuesSupported = [..algorithms];
        }
        if (methods.Count > 0) {
            discovery.Document.IdTokenEncryptionEncValuesSupported = [..methods];
        }
        return Task.FromResult(AdviseResult.Continue);
    }
}
