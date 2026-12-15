using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Advice;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Commands;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Security.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Security.Skeleton.Services;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Handlers;

/// <summary>
///     OAuth 2.0 Device Authorization Endpoint per
///     <seealso href="https://www.rfc-editor.org/rfc/rfc8628.html#section-3.1">
///         RFC 8628: OAuth 2.0 Device Authorization
///         Grant §3.1: Device Authorization Request
///     </seealso>
///     .
///     Creates a device code and a user code pair, returning them to the
///     client along with the verification URI and polling interval.
///     User codes use an 8-character human-readable alphabet with a dash separator
///     (formatted as XXXX-XXXX) excluding visually ambiguous characters.
/// </summary>
public sealed class DeviceAuthorizeHandler<TApp, TToken>(
    Schemata.Authorization.Skeleton.Managers.IApplicationManager<TApp> applications,
    IClientAuthenticationService<TApp>     client,
    ITokenStore<TToken>                    tokens,
    IOptions<SchemataAuthorizationOptions> options,
    IOptions<JsonSerializerOptions>        json,
    TimeProvider?                          time = null
) : DeviceAuthorizeEndpoint
    where TApp : SchemataApplication
    where TToken : SchemataToken, new()
{
    private const    string       UserCodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private readonly TimeProvider _time            = time ?? TimeProvider.System;

    public override async Task<AuthorizationResult> DeviceAuthorizeAsync(
        DeviceAuthorizeRequest             request,
        Dictionary<string, List<string?>>? headers,
        AdviceContext                      context,
        CancellationToken                  ct
    ) {

        var application = (await client.AuthenticateAsync(null, ClientAuthenticationForm.Build(
            request.ClientId, request.ClientSecret, request.ClientAssertion, request.ClientAssertionType),
            headers, ct, CanonicalIssuer.Combine(options.Value.Issuer, Endpoints.Device)))?.Application;

        if (string.IsNullOrWhiteSpace(application?.ClientId)) {
            throw new OAuthException(OAuthErrors.InvalidClient, AuthorizationResources.INVALID_CLIENT_CREDENTIALS);
        }

        var authorizeContext = new DeviceAuthorizeContext<TApp> {
            Request     = request,
            Application = application,
        };

        switch (await Advisor.For<IDeviceAuthorizeAdvisor<TApp>>()
                             .RunAsync(context, authorizeContext, ct)) {
            case AdviseResult.Continue:
                break;
            case AdviseResult.Handle when authorizeContext.Result is { } result:
                return result;
            case AdviseResult.Block:
            default:
                throw new OAuthException(OAuthErrors.InvalidClient, AuthorizationResources.INVALID_CLIENT_CREDENTIALS);
        }

        var now    = _time.GetUtcNow().UtcDateTime;
        var expiry = now + options.Value.DeviceCodeLifetime;

        var dc = new TToken {
            Application = application.CanonicalName,
            Type            = TokenTypes.DeviceCode,
            Status          = TokenStatuses.Valid,
            ReferenceId     = GenerateDeviceCode(),
            Payload = JsonSerializer.Serialize(new DeviceCodePayload {
                Scope = request.Scope,
                ClientId = application.ClientId,
            }, json.Value),
            ExpireTime = expiry,
        };

        TToken? uc = null;
        await tokens.CreateAsync(dc, ct, async (transaction, cancellation) => {
            uc = new TToken {
                Application = application.CanonicalName,
                Type        = TokenTypes.UserCode,
                Status      = TokenStatuses.Valid,
                ReferenceId = GenerateUserCode(),
                Payload = JsonSerializer.Serialize(new UserCodePayload {
                    DeviceCodeName = dc.Name,
                    Scope          = request.Scope,
                    ClientId       = application.ClientId,
                }, json.Value),
                ExpireTime = expiry,
            };
            await tokens.CreateAsync(uc, transaction, cancellation);
            await applications.EnlistTokenPublicationAsync(transaction, [dc, uc], cancellation);
        });

        var userCode = uc?.ReferenceId
                    ?? throw new InvalidOperationException("The user code token was not staged.");

        var query = QueryString.Create(new Dictionary<string, string?> {
            { Parameters.UserCode, userCode },
            { Parameters.CodeType, TokenTypeUris.UserCode },
        });

        return AuthorizationResult.Content(new DeviceAuthorizationResponse {
            DeviceCode      = dc.ReferenceId,
            UserCode        = userCode,
            VerificationUri = options.Value.DeviceVerificationUri,
            VerificationUriComplete = !string.IsNullOrWhiteSpace(options.Value.DeviceVerificationUri)
                ? $"{options.Value.DeviceVerificationUri}{query.ToUriComponent()}"
                : null,
            ExpiresIn = (int)options.Value.DeviceCodeLifetime.TotalSeconds,
            Interval  = options.Value.DeviceCodeInterval,
        });
    }

    private static string GenerateDeviceCode() { return Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32)); }

    private static string GenerateUserCode() {
        Span<char> code = stackalloc char[9];

        for (var i = 0; i < 8; i++) {
            var offset = i >= 4 ? i + 1 : i;
            code[offset] = UserCodeAlphabet[RandomNumberGenerator.GetInt32(UserCodeAlphabet.Length)];
        }

        code[4] = '-';
        return new(code);
    }
}
