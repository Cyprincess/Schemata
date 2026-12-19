#nullable enable

using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Security.Skeleton.Entities;

namespace Schemata.Authorization.Foundation.Advisors;

/// <summary>Advertises the configured signed and encrypted JAR capabilities.</summary>
public sealed class AdviceDiscoveryRequestObject<TSecurity>(
    RequestObjectDecrypter<TSecurity> decrypter,
    IOptions<JwtSecuredAuthorizationRequestsOptions> options,
    IOptions<PushedAuthorizationRequestsOptions> par,
    IExternalRequestObjectResolver? external = null
) : IDiscoveryAdvisor
    where TSecurity : SchemataSecurity, new()
{
    public int Order => AdviceDiscoveryTokenExchange.DefaultOrder + 20_000_000;

    public async Task<AdviseResult> AdviseAsync(
        AdviceContext ctx,
        DiscoveryContext discovery,
        CancellationToken ct = default
    ) {
        if (discovery.Document is not { AuthorizationEndpoint: not null } document) {
            return AdviseResult.Continue;
        }

        document.RequestParameterSupported = !par.Value.RequireForAllClients;

        var requireSigned = options.Value.RequireForAllClients;
        var signing = options.Value.SigningAlgorithms
            .Where(value => !requireSigned || value != SecurityAlgorithms.None)
            .OrderBy(value => value)
            .ToList();
        if (signing.Count > 0) {
            discovery.Document.RequestObjectSigningAlgValuesSupported = signing;
        }
        if (signing.Count > 0 || requireSigned) {
            discovery.Document.RequireSignedRequestObject = requireSigned;
        }

        if (options.Value.ContentEncryptionAlgorithms.Count > 0) {
            var encryption = await decrypter.GetSupportedAlgorithmsAsync(ct);
            if (encryption.Count > 0) {
                discovery.Document.RequestObjectEncryptionAlgValuesSupported = encryption.ToList();
                discovery.Document.RequestObjectEncryptionEncValuesSupported = options.Value.ContentEncryptionAlgorithms
                    .OrderBy(value => value)
                    .ToList();
            }
        }

        if (external is not null && !par.Value.RequireForAllClients) {
            document.RequestUriParameterSupported = true;
            document.RequireRequestUriRegistration = true;
        }

        return AdviseResult.Continue;
    }
}
