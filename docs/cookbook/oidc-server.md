# OIDC authorization server

## What you'll build

Run a public OpenID Connect client against a Schemata host. The client uses authorization code
with PKCE and validates the ID token it receives from the token endpoint. The host and client run
separately: the authorization server owns login, consent and issuance; the client owns its callback
and local sign-in state.

## Prerequisites

- Complete the [Identity guide](../guides/identity.md) and create a user who can sign in. Keep the
  Identity registrations, JSON configuration, entity sets and repositories.
- From the [Authorization guide](../guides/authorization.md), take the authorization entity sets,
  their repositories, `AdviceAddResourceName<TEntity>`, the local cache registration, and the issuer
  signing-key seed. Use `https://localhost:5001` as the issuer and serve it with a trusted certificate.
  Skip the Student bearer policy and the `student-app` client seed if you only need OIDC.
- Add `Schemata.Authorization.Identity` for the `.UseIdentity<TUser>()` bridge. For manual
  composition, include `Schemata.Authorization.Foundation` and `Schemata.Identity.Foundation`.
- Run a relying party with an HTTPS callback at `https://localhost:5003/callback`, or replace that
  value throughout with your registered callback. Implement the server's interaction page at
  `https://localhost:5001/consent` as described below.

## Step 1: Install authorization code with PKCE

Replace the `UseAuthorization(...)` call inside `UseSchemata` and keep the existing `UseSecurity()`
registration. The code flow enables `/Connect/Authorize`, `/Connect/Token` and `/Connect/Interact`,
plus the `query` and `form_post` callback modes. `UseUserInfo()` enables `/Connect/Profile`.

```csharp
using Microsoft.AspNetCore.Builder;
using Schemata.Authorization.Skeleton;
using Schemata.Identity.Skeleton.Entities;

schema.UseAuthorization(options => {
    options.Issuer = "https://localhost:5001";
    options.InteractionUri = "https://localhost:5001/consent";
    options.AccessTokenFormat = AuthorizationConstants.TokenFormats.Jwt;
})
.UseAuthorizationCodeFlow()
.UseUserInfo()
.UseIdentity<SchemataUser>();
```

The authorization bridge selects the user type from your existing Identity installation. It resolves
end-user subjects and contributes user claims. Register the naming advisor for consent rows as well
as tokens, inside your existing `schema.ConfigureServices` callback:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Entity.Repository.Advisors;

services.TryAddEnumerable(
    ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataAuthorization>, AdviceAddResourceName<SchemataAuthorization>>());
```

## Step 2: Register a public client

Initialize a fresh sample database with the configured Identity, Security, and Authorization
models and seed the issuer key. Run this in the same startup service scope.
A public client sends its `client_id` and PKCE verifier on exchange; it does not carry a client secret.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;

var scopes = scope.ServiceProvider.GetRequiredService<IScopeManager<SchemataScope>>();
foreach (var name in new[] { "openid", "profile" })
{
    if (await scopes.FindByNameAsync(name) is null)
        await scopes.CreateAsync(new SchemataScope { Name = name, DisplayName = name });
}

var clients = scope.ServiceProvider.GetRequiredService<IApplicationManager<SchemataApplication>>();
if (await clients.FindByClientIdAsync("my-spa") is null)
{
    await clients.CreateAsync(new SchemataApplication {
        Name = "my-spa",
        ClientId = "my-spa",
        ClientName = "My SPA",
        TokenEndpointAuthMethod = AuthorizationConstants.ClientAuthMethods.None,
        GrantTypes = [AuthorizationConstants.GrantTypes.AuthorizationCode],
        ResponseTypes = ["code"],
        IdTokenSignedResponseAlg = AuthorizationConstants.SigningAlgorithms.RsaSha256,
        Scope = "openid profile",
        RedirectUris = ["https://localhost:5003/callback"],
        Permissions = ["e:/Connect/Authorize", "e:/Connect/Token"],
    });
}
```

Client metadata admits the requested grant, response type and scopes. Endpoint permissions are
separate. The `openid` scope selects the OIDC profile; the two scope rows supply the discovery and
consent labels. The key seed's storage `Algorithm` is `SecurityConstants.Algorithms.Rsa` (`rsa`);
`IdTokenSignedResponseAlg` is a separate JOSE setting (`RS256`).

## Step 3: Handle login and consent

The host implements the page configured in `InteractionUri`. `/Connect/Authorize` sends the user
there with `code` and `code_type` when the request needs login, fresh authentication or consent.
These values describe the interaction, not the code the relying party exchanges.

1. Read `GET /Connect/Interact` with both parameters. Display the returned application and scopes.
2. If the user needs to sign in, call `POST /Authenticate/Login` on the authorization server. Send
   the Identity JSON body with `username`, `password` and `use_cookies: true` so a successful login
   sets the host session cookie. Pass authentication context requests such as `acr_values` from
   the interaction's `request` to the login form, and handle any required second factor.
3. Submit `code` and `code_type` as a URL-encoded form to `POST /Connect/Interact` in a browser
   navigation. Use `action=deny` on the Deny button; omission or `action=approve` approves.
   Send the host cookie and any antiforgery field required by your host for both actions.
   Anonymous approval returns `401`. The denial response returns `access_denied` using the
   selected callback mode with the original `state`. For OIDC Session Management, the callback's
   `session_state` reflects the browser's OP state when the user submits the form.
   Handle both success and refusal at the RP callback.

## Step 4: Request and exchange a code

Fetch discovery with `curl https://localhost:5001/.well-known/openid-configuration`. Check that the
returned issuer is exactly the URL you configured and that the document lists the authorize, token
and JWKS URLs. Start a new authorization attempt for every code exchange. This local example
constructs one request with the Bash shell and OpenSSL; an application should use its OIDC client
library to generate and retain the equivalent values.

```bash
VERIFIER=$(openssl rand -base64 32 | tr '+/' '-_' | tr -d '=')
CHALLENGE=$(printf '%s' "$VERIFIER" | openssl dgst -sha256 -binary | openssl base64 | tr '+/' '-_' | tr -d '=')
STATE=$(openssl rand -hex 32)
NONCE=$(openssl rand -hex 32)
printf '%s\n' "https://localhost:5001/Connect/Authorize?response_type=code&client_id=my-spa&redirect_uri=https%3A%2F%2Flocalhost%3A5003%2Fcallback&scope=openid%20profile&code_challenge=$CHALLENGE&code_challenge_method=S256&state=$STATE&nonce=$NONCE"
```

Open the printed URL and complete login and consent. The successful callback carries `code`, the
supplied `state`, and the authorization server's `iss`. Check `state` against this attempt and `iss`
against the discovery issuer before exchange. Copy the URL-decoded `code` to `AUTH_CODE` in the
same shell, and send the exact original redirect URI and verifier:

```bash
curl --data-urlencode 'grant_type=authorization_code' \
     --data-urlencode 'client_id=my-spa' \
     --data-urlencode 'redirect_uri=https://localhost:5003/callback' \
     --data-urlencode "code=$AUTH_CODE" \
     --data-urlencode "code_verifier=$VERIFIER" \
     https://localhost:5001/Connect/Token
```

The response includes `access_token`, `id_token`, `token_type` and `expires_in`. Use the access token
with APIs and UserInfo. Establish your application's login only after validating the ID token as
described below. This request omits `offline_access`, so it does not receive a refresh token.

## Step 5: Validate the callback and tokens

### Browser client validation

Use a maintained OIDC client library with the code flow and S256 PKCE. Keep the verifier, state,
nonce and expected issuer together for one pending authorization, and consume that attempt once.
Check the callback `state` and decoded `iss` before redeeming a code or accepting an error as an
issuer response. An explicit `response_mode=form_post` delivers the same code-only parameters in a
form POST; use a callback capable of receiving that request. The authorization HTML uses
`Content-Type: text/html`. By default the controller applies `Cache-Control: no-store`,
`Pragma: no-cache`, `X-Frame-Options: DENY`, and `Content-Security-Policy: frame-ancestors 'none'`
unless the host already supplied CSP. The browser callback does not carry access or ID tokens
in this profile. See [RFC 9207 §2.4](https://www.rfc-editor.org/rfc/rfc9207.html#section-2.4)
and [Form Post Response Mode §2](https://openid.net/specs/oauth-v2-form-post-response-mode-1_0.html#FormPostResponseMode).

Validate the ID token signature using trusted issuer keys and the agreed signing algorithm, then
validate its exact issuer, audience (`my-spa` in this recipe), expiry, and the nonce from this attempt.
Apply the library's remaining [OIDC Core ID-token checks](https://openid.net/specs/openid-connect-core-1_0.html#IDTokenValidation),
including those for multiple audiences or a requested authentication age. For an encrypted ID token,
use the client's private key to decrypt the envelope, then validate the inner signed token. If you
call UserInfo, require the returned `sub` to match the validated ID token's `sub`.

If the browser fetches the token endpoint or UserInfo across origins, apply a named policy only
to those routes. Use the exact HTTPS origin, without the callback path:

```csharp
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

// Inside UseSchemata:
schema.UseCors(cors => cors.AddPolicy(BrowserClientCors.PolicyName, policy => policy
    .WithOrigins("https://localhost:5003")
    .WithMethods("GET", "POST", "OPTIONS")
    .WithHeaders("Authorization", "Content-Type", "DPoP")
    .WithExposedHeaders("DPoP-Nonce")));
schema.Services.AddSingleton<ICorsPolicyProvider, BrowserClientCors>();
```

```csharp
// In the same file, after the host setup:
sealed class BrowserClientCors(IOptions<CorsOptions> options) : ICorsPolicyProvider
{
    public const string PolicyName = "BrowserClient";

    public Task<CorsPolicy?> GetPolicyAsync(HttpContext context, string? policyName) {
        if (policyName is null && (context.Request.Path == "/Connect/Token"
                                || context.Request.Path == "/Connect/Profile")) {
            policyName = PolicyName;
        }

        return Task.FromResult(options.Value.GetPolicy(policyName ?? options.Value.DefaultPolicyName));
    }
}
```

For a path issuer, include the issuer path in both endpoint matches. Navigate to the authorization
endpoint and submit the consent form from the host page; neither operation depends on CORS.
Redirect registration and CORS admission are independent. The modern profile uses Code with S256
and returns access tokens only at the token endpoint, as required by [RFC 10017 §7.2](https://www.rfc-editor.org/rfc/rfc10017.html#section-7.2).
Keep the default checks and leave implicit, hybrid, `none`, and password features disabled
for this recipe. The [historical choices](../documents/authorization.md#historical-security-profiles)
are explicit alternatives, not part of this profile.

### Optional browser capabilities

| Capability | Host setup | Client responsibility |
| --- | --- | --- |
| Refresh | Install `UseRefreshTokenFlow()`, register `refresh_token` in the client's `GrantTypes` and allow `offline_access` in `Scope`. Request `offline_access` during authorization. | Keep the current refresh token, serialize refresh operations, and replace the predecessor with the returned successor. Do not retry a consumed refresh token. |
| Proof of possession | Install `UseDemonstratingProofOfPossession()` and set `DpopBoundAccessTokens` on the client, or use `options => options.RequireForAllClients()` to require DPoP across the host. | Keep the same key for a bound grant. On `use_dpop_nonce`, use the returned `DPoP-Nonce` in a fresh proof, then retry. Send bound access tokens using the `DPoP` authorization scheme and resource proof. |
| OP session checking | Install `UseSessionManagement()`; discovery advertises `check_session_iframe`, and OIDC callbacks with OP state include `session_state`. | Check message origin and source. Send `client_id + " " + session_state` to the discovered iframe with the exact OP origin. Handle `unchanged`, `changed` and `error`; on `changed`, use `prompt=none` to check the OP session again. Verify behavior under your browser's third-party cookie policy. |
| RP-initiated logout | Install `UseEndSession()` and register the exact `PostLogoutRedirectUris` for the client. Implement the interaction page for confirmation. | Send `id_token_hint`, `post_logout_redirect_uri` and a fresh `state` to the advertised endpoint. If the ID token is encrypted to the client's own key, use `client_id` without a hint and follow confirmation. Validate the returned state before completing local logout. |

For the protocol boundaries, see [DPoP](https://www.rfc-editor.org/rfc/rfc9449.html),
[OIDC Session Management §3](https://openid.net/specs/openid-connect-session-1_0.html#ChangeNotification),
and [RP-Initiated Logout §§2–3](https://openid.net/specs/openid-connect-rpinitiated-1_0.html#RPLogout).
When back-channel logout and Scheduling are installed, expect the RP callback only after
the OP confirms notification success within its observation deadline. If the OP shows
`server_error`, its local session may already be cleared; the RP should not expect a success
callback or a returned `state`.
See [back-channel delivery](../documents/authorization.md#background-jobs).

### Browser verification scope

The HTTP tests inspect approval and denial redirects, form POST fields, and authorize and
token CORS headers. `BrowserProfileHostShould` also checks the DPoP nonce challenge and retry.
They do not run browser JavaScript or verify receipt by an external RP. On your deployment,
verify approval and denial navigation, callback state and issuer, the form POST, preflight from
both allowed and disallowed origins, and JavaScript access to `DPoP-Nonce` when DPoP is enabled.

## Common pitfalls

- **Discovery fails:** use an absolute HTTPS issuer and seed a valid key that can serve `RS256`.
  OIDC discovery requires a usable `RS256` signing row. `InteractionUri` must also be absolute.
- **Issuance fails for a missing encryption key:** the default access-token format is `Jwe`; this
  recipe deliberately sets `Jwt`. If you select JWE, register issuer encryption material.
- **Consent or issuance fails on `Name`:** register the consuming application's naming advisor
  for both `SchemataAuthorization` and `SchemataToken`. The framework derives canonical names from
  the resource names you supply.
- **Exchange fails with `invalid_grant`:** check the original client, exact redirect URI and
  verifier. Do not reuse a code; the default single-use policy can also revoke tokens after replay.
- **ID token missing:** request the registered `openid` scope and sign in as an end user. An
  OAuth-only grant issues access tokens without an ID token.

## See also

- [Authorization protocol matrix](../documents/authorization.md#protocol-requirement-matrix)
  for the HTTP requirements and deployment choices.
- [Historical security profiles](../documents/authorization.md#historical-security-profiles)
  for explicit downgrades and their effects.
- [Authorization token lifecycle](../documents/authorization-token-lifecycle.md) for token
  validation, refresh rotation and revocation.
