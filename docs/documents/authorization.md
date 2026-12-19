# Authorization

`Schemata.Authorization.Foundation` implements an OAuth 2.0 / OpenID Connect authorization server.
`UseAuthorization()` registers the core. Its builder selects the application, authorization, scope
and subject-mapping types, and each flow method installs its own capabilities.

## Where the code lives

| Concern | Source |
| --- | --- |
| Builder and feature activation | `src/Schemata.Authorization.Foundation/Extensions/SchemataBuilderExtensions.cs`, `src/Schemata.Authorization.Foundation/Extensions/SchemataAuthorizationBuilderExtensions.cs`, `src/Schemata.Authorization.Foundation/Features/SchemataAuthorizationFeature.cs` |
| HTTP wire and error handling | `src/Schemata.Authorization.Foundation/Controllers/ConnectController.cs`, `src/Schemata.Authorization.Foundation/Controllers/ConnectControllerConvention.cs`, `src/Schemata.Authorization.Foundation/Filters/OAuthExceptionFilter.cs` |
| Authorization, exchange and publication | `src/Schemata.Authorization.Foundation/Handlers/AuthorizeHandler.cs`, `src/Schemata.Authorization.Foundation/Handlers/AuthorizationCodeHandler.cs`, `src/Schemata.Authorization.Foundation/Services/AuthorizationSignInService.cs` |
| Application administration and lifecycle | `src/Schemata.Authorization.Foundation/Managers/SchemataApplicationManager.cs`, `src/Schemata.Authorization.Foundation/Mutations/ApplicationResourceMutation.cs`, `src/Schemata.Authorization.Foundation/Handlers/RegisterHandler.cs` |
| Identity integration | `src/Schemata.Authorization.Identity/Features/SchemataAuthorizationIdentityFeature.cs`, `src/Schemata.Authorization.Identity/IdentitySubjectProvider.cs`, `src/Schemata.Authorization.Identity/Extensions/OpSessionIdentityObserver.cs` |

## Enabling the server

Use the [Authorization guide](../guides/authorization.md) for a client-credentials host, or the
[OIDC recipe](../cookbook/oidc-server.md) for user login and authorization code with PKCE.

The default `UseAuthorization` overload selects `SchemataApplication`, `SchemataAuthorization`,
`SchemataScope` and `SchemataSubjectMapping`. The generic overload supplies substitutes for those
four types. Both take an optional `Action<SchemataAuthorizationOptions>` and return
`SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping>`. The security feature selects
the stored security and token types independently.

Supply resource names explicitly or through a consumer-owned `IRepositoryAddAdvisor<TEntity>`
before canonical-name derivation. Cover applications, scopes, authorizations, ordinary token and
security rows, and subject mappings, including those created during protocol handling. See
[consumer-owned names](repository/mutation-pipeline.md#consumer-owned-resource-names).
Refresh-family marker rows are a separate internal store case; see
[refresh family fencing](authorization-token-lifecycle.md#refresh-family-fencing).

## Native management surfaces

Use `IApplicationManager<TApp>`, `IScopeManager<TScope>` and `ITokenStore<TToken>` for in-process
administration. Dynamic client registration serves OAuth clients; [SCIM Applications](scim.md#authorization-applications)
serves delegated provisioning. The authorization feature does not register generic Resource HTTP
or gRPC management routes. Applications that expose their own Resource endpoints choose their
operations, transport and authorization policy explicitly. `/Connect`, discovery, JWKS, redirects
and cookies are separate HTTP protocol surfaces.

Sources: `src/Schemata.Authorization.Foundation/Features/SchemataAuthorizationFeature.cs`,
`Managers/SchemataApplicationManager.cs`, `Managers/SchemataScopeManager.cs`,
`src/Schemata.Security.Skeleton/Services/ITokenStore.cs`, and
`src/Schemata.Authorization.Scim/Features/SchemataAuthorizationScimFeature.cs`.

## What the core feature registers

`SchemataAuthorizationFeature` depends on authentication and the HTTP transport. Its coordinator
reads the configured `ISecurityEntityProvider` during service configuration, requires exactly one
security feature, and closes the deferred flow types with that provider's `TSecurity` and `TToken`.
`UseSecurity()` and `UseAuthorization()` may be called in either order. The closed feature:

- Validates `SchemataAuthorizationOptions` in `PostConfigure`: the `Issuer` is required, and a
  blank value throws `InvalidOperationException`.
- Collects the registered `IAuthorizationFlowFeature` instances, sorts them by `Order`, and calls
  `ConfigureServices` on each — this is how flow methods contribute their handlers and advisors.
- Adds the controller as a `SchemataApplicationPart` and inserts `OAuthRequestBinderProvider` at
  the front of the MVC model-binder chain so OAuth form/query parameters bind to the OAuth model
  types instead of the default MVC binders.
- Registers three scoped managers — `IApplicationManager<TApp>`, `IScopeManager<TScope>`, and
  `IAuthorizationManager<TAuth>` — and resolves the unified token store `ITokenStore<TToken>`
  that the security feature registered through `AddTokenStores<TToken>()`: the plain slot is
  repository-backed, and the `nonce`, `jti`, and `rate-slot` slots are cache-backed. Unknown keyed
  token-store resolution fails.
- Registers Basic, POST-secret and public-client identification with `IClientAuthenticationService<TApp>`.
  `UseClientAssertionAuthentication()` adds `client_secret_jwt` and `private_key_jwt`.
- Registers dispatch, mutation owners, the default stateful validator, and sign-in, discovery and
  session services through `AddAuthorizationExecution`. Endpoint handlers share the request's
  `AdviceContext`; HTTP rendering stays at the controller.
- Registers the configured `BearerScheme` with `SchemataAuthenticationHandler<TApp, TSecurity, TToken>`
  through `AddAuthentication()`. `ConnectController` renders issued token responses and
  authorization callbacks through the transport-neutral sign-in service.
- Registers `TokenCleanupJob<TToken>` and schedules it through the Scheduling job model — see
  below.

## Endpoints

For a root issuer the routes start at `/Connect`. For a path issuer they start at
`{issuerPath}/Connect`. `ConnectControllerConvention` removes actions whose capability is absent
before MVC matches requests. A whole missing route returns 404; an absent HTTP method can return
405 if a sibling method uses the same route. Shared actions such as `Token` and `Interact` remain
while a flow enables them. Discovery and the Profile policy reflect installed capabilities.

| Method                    | Route                 | Action                                                | Spec                                                          |
| ------------------------- | --------------------- | ----------------------------------------------------- | ------------------------------------------------------------- |
| `GET` / `POST`            | `/Connect/Authorize`  | `AuthorizeGet` / `AuthorizePost`                      | RFC 6749 §3.1, Authorization Endpoint                         |
| `POST`                    | `/Connect/Token`      | `Token`                                               | RFC 6749 §3.2, Token Endpoint                                 |
| `POST`                    | `/Connect/Device`     | `Device`                                              | RFC 8628 §3.1, Device Authorization Request                   |
| `GET` / `POST` / `DELETE` | `/Connect/Interact`   | `Interact` / `ApproveInteraction` / `DenyInteraction` | consent interaction                                           |
| `POST`                    | `/Connect/Introspect` | `Introspect`                                          | RFC 7662 §§2.1–2.2, Introspection Request and Response        |
| `POST`                    | `/Connect/Revoke`     | `Revoke`                                              | RFC 7009 §§2.1–2.2, Revocation Request and Response            |
| `GET` / `POST`            | `/Connect/Profile`    | `Profile` (bearer-authorized)                         | OpenID Connect Core 1.0 §5.3, UserInfo Endpoint               |
| `POST` | `/Connect/Register` | `Register` | OIDC Dynamic Client Registration 1.0 §3.1 |
| `GET` / `PUT` / `DELETE` | `/Connect/Register/{clientId}` | `RegisterRead` / `RegisterReplace` / `RegisterDelete`; each write verb is opt-in | RFC 7592 §2 |
| `GET` / `POST`            | `/Connect/EndSession` | `EndSessionGet` / `EndSessionPost`                    | OpenID Connect RP-Initiated Logout 1.0 §2, RP-Initiated Logout |
| `POST` | `/Connect/Par` | `Par` | Pushed authorization requests; `UsePushedAuthorizationRequests()` |
| `GET` | `/Connect/CheckSession` | `CheckSession` | OP iframe; `UseSessionManagement()` |

`IAuthorizationSignInService` produces tokens or callback parameters. `ConnectController` passes
results to the JSON writer or renders the callback through `ResponseModeService` as query, fragment,
or `form_post`. For interaction approvals the controller passes the current HTTP principal to the
handler.

A root issuer serves OAuth metadata at `/.well-known/oauth-authorization-server` and keys at
`/.well-known/jwks`. With the authorize capability installed, it also serves
`/.well-known/openid-configuration`; that document requires a usable `RS256` signing key. For
`https://auth.example.com/issuer1`, OIDC and JWKS append their suffixes to the issuer path
(`/issuer1/.well-known/...`), while [RFC 8414 §3.1](https://www.rfc-editor.org/rfc/rfc8414.html#section-3.1)
inserts its suffix before the path (`/.well-known/oauth-authorization-server/issuer1`). The root
or alternate transformed routes are not aliases.

Issuer configuration is accepted only as an absolute HTTPS URI with an authority and without
userinfo, query, fragment, or a non-root trailing slash. The value is preserved verbatim as the
metadata `issuer`, token `iss`, and prefix of advertised protocol endpoints. OIDC and OAuth routes
share `DiscoveryHandler<TScope, TSecurity>` and its `IDiscoveryAdvisor` pipeline. The document
advertises host-wide capabilities rather than per-client permissions. The controller convention
and endpoint metadata use the same installed request-handler registrations. Grant advisors and
configured response types report server selections, not a promise that a particular client or
request can use them. Client metadata (`GrantTypes`, `ResponseTypes`, and `Scope`), endpoint
permissions, feature policy, and usable key material still govern effective admission.
`scopes_supported` lists stored scope names and is omitted when none exist. `jwks_uri` targets
the issuer-derived JWKS route. Without the authorize handler, OAuth metadata still publishes
but has empty response types and modes and omits browser authorization fields. OIDC metadata
is not mapped in that profile.

## Interaction redirect

`/Connect/Authorize` delegates login and consent to the host's `InteractionUri`. When an authorize
request needs user interaction, `AuthorizeHandler` stores its normalized parameters in a short-lived
token and returns `302` with `code` and `code_type`. The page signs in the user and passes the two
values back to `/Connect/Interact` to approve the request. The code and device features require an
absolute `InteractionUri` and `DeviceVerificationUri`, respectively, when options resolve. See
[Handle login and consent](../cookbook/oidc-server.md#step-3-handle-login-and-consent) for the HTTP steps.

`GET /Connect/Interact` returns the normalized request, client and scope metadata. Relay
`request.acr_values` into Identity login to request an authentication class. Identity selects a
class supported by the performed authentication, falling back to the performed class when no
voluntary value can be satisfied. The server rechecks essential claims and configured step-up
requirements on approval, and issuance projects the resulting authentication event to tokens.

A valid `prompt=none` request without a session returns an authorization error callback with
`login_required` (OIDC Core §3.1.2.1). Approval from an unauthenticated caller returns `401` directly
from `POST /Connect/Interact`.

The device flow reuses `/Connect/Interact` and carries its end-user verification code in the
`user_code` parameter, the name RFC 8628 §3.2 gives that value in the device authorization response
and §3.3 has the user type at the verification URI. `DeviceInteractionHandler` reads
`InteractRequest.UserCode` for every device interaction — details, approve, and deny.
`InteractRequest.Code` carries the opaque interaction reference minted by `/Connect/Authorize`.

`InteractionUri` serves authorization and logout interactions. Identity's separate `LoginUri`
serves ordinary cookie challenges and carries a protected local `continue` parameter. See
[Identity](identity.md) for that continuation flow.

## Flows

Each method on `SchemataAuthorizationBuilder` adds one or more flow features. The grant types and
endpoints below are the ones the code implements:

| Builder method               | Grant type / endpoint                                             | Flow feature                                                            |
| ---------------------------- | ----------------------------------------------------------------- | ----------------------------------------------------------------------- |
| `UseAuthorizationCodeFlow()`              | `authorization_code` (+ PKCE), `/Connect/Authorize`               | `AuthorizationCodeFlowFeature` (+ `TokenFeature`, `InteractionFeature`) |
| `UseImplicitFlow()` | Adds `token`, `id_token`, `id_token token` and fragment mode to an installed authorization-code endpoint | `ImplicitFlowFeature`; advertises `implicit` |
| `UseHybridFlow()` | Adds `code token`, `code id_token`, `code id_token token` and fragment mode to that endpoint | `HybridFlowFeature`; advertises `implicit` |
| `UseNoneFlow()` | Adds exclusive `none` to that endpoint | `NoneFlowFeature`; response metadata, no new grant |
| `UseClientCredentialsFlow()` | `client_credentials`                                              | `ClientCredentialsFlowFeature`                                          |
| `UseRefreshTokenFlow()`      | `refresh_token`                                                   | `RefreshTokenFlowFeature`                                               |
| `UseDeviceFlow()`            | `urn:ietf:params:oauth:grant-type:device_code`, `/Connect/Device` (RFC 8628 §§3.1, 3.4) | `DeviceFlowFeature` (+ `InteractionFeature`)                            |
| `UseTokenExchange()`         | `urn:ietf:params:oauth:grant-type:token-exchange` (RFC 8693 §2.1)                       | `TokenExchangeFeature`                                                  |
| `UseJwtBearerGrant()` | `urn:ietf:params:oauth:grant-type:jwt-bearer` (RFC 7523 §3.1; needs a trusted issuer) | `JwtBearerGrantFeature<TApp, TToken>` |
| `UseResourceOwnerPasswordFlow()` | Historical `password` token grant; requires an `IResourceOwnerPasswordValidator` | `ResourceOwnerPasswordFlowFeature`; advertises `password` |
| `UseJwtSecuredAuthorizationRequests()` | By-value Request Object reader, validation and registration advisors; adds no endpoint | `JwtSecuredAuthorizationRequestsFeature`; advertises request support and configured/usable algorithms |
| `UsePushedAuthorizationRequests()` | `/Connect/Par`, handle redemption and registration advisors; adds `TokenFeature`, not an authorize endpoint or JAR | `PushedAuthorizationRequestsFeature`; advertises effective PAR endpoint and policy when authorize is installed |
| `UseSessionManagement()` | `/Connect/CheckSession`, OP state store and `session_state` advisor | `SessionManagementFeature`; advertises `check_session_iframe` |
| `UseRichAuthorizationRequests()` | `authorization_details` at `/Connect/Authorize` (RFC 9396 §6; ignored when the feature is absent) | `RichAuthorizationRequestsFeature<TApp>`                              |
| `UseResourceIndicators()`    | `resource` at `/Connect/Authorize` and `/Connect/Token` (RFC 8707 §§2-2.2; ignored when the feature is absent) | `ResourceIndicatorsFeature<TApp>`                                       |
| `UseClaimsParameter()`       | `claims` at `/Connect/Authorize` (OIDC Core §5.5; ignored when the feature is absent) | `ClaimsParameterFeature<TApp>`                                                  |
| `UseClientAssertionAuthentication()` | `client_secret_jwt` / `private_key_jwt` client authentication channels (RFC 7523 §2) | `ClientAssertionAuthenticationFeature<TApp, TSecurity, TToken>` |
| `UseIntrospection()`         | `/Connect/Introspect` (RFC 7662 §§2.1–2.2)                                             | `IntrospectionFeature`                                                  |
| `UseRevocation()`            | `/Connect/Revoke` (RFC 7009 §§2.1–2.2)                                                 | `RevocationFeature`                                                     |
| `UseDynamicClientRegistration()` | Installs POST and GET; see [registration token management](authorization-token-lifecycle.md#registration-access-token-rotation) | `DynamicRegistrationFeature` |
| `UseRegistrationReplace()` / `UseRegistrationDelete()` | Enable registration PUT or DELETE separately | `RegistrationReplaceFeature`, `RegistrationDeleteFeature` |
| `UseUserInfo()`              | `/Connect/Profile` (OpenID Connect Core 1.0 §5.3)                                     | `UserInfoFeature`                                                       |
| `UseEndSession()`            | `/Connect/EndSession` (OpenID Connect RP-Initiated Logout 1.0 §2)                     | `EndSessionFeature`                                                     |
| `UseFrontChannelLogout()`    | front-channel logout metadata                                     | `FrontChannelLogoutFeature`                                             |
| `UseBackChannelLogout()`     | back-channel logout queue + notifier                              | `BackChannelLogoutFeature`                                              |
| `UsePairwiseSubjects()` | Pairwise `sub` projection and discovery (OIDC Core 1.0 §8) | `PairwiseSubjectsFeature<TApp, TSubjectMapping>` |

Implicit, hybrid, and `none` are explicit historical options. Their features amend response policy;
install `UseAuthorizationCodeFlow()` for the shared authorize/interaction handlers. Discovery reads
the final host-wide `AllowedResponseTypes`/`AllowedResponseModes`; client metadata still restricts
admission. JAR, PAR, and session management are independently installed capabilities, not grants.

### Historical security profiles

The relevant boundary is an **access token in the authorization response**: `token`,
`id_token token`, `code token`, and `code id_token token` do this. Under
[RFC 10017 §7.2](https://www.rfc-editor.org/rfc/rfc10017.html#section-7.2), browser-based clients MUST
use authorization code, and the authorization server MUST issue access tokens only at the token
endpoint, not in the authorization response. Those variants are historical opt-in downgrades, not
that browser profile. [RFC 9700 §2.1.2](https://www.rfc-editor.org/rfc/rfc9700.html#section-2.1.2)
says clients SHOULD NOT use such responses unless injection is prevented and leakage mitigated;
it recommends `code` or another token-endpoint-access-token response, explicitly `code id_token`.

Pure `id_token` and `code id_token` return an ID token rather than a front-channel access token;
the access-token prohibition alone does not reject them. `code` returns a code; exclusive `none`
returns no code or token. These distinctions do not establish whole-profile compliance.
`UseResourceOwnerPasswordFlow()` is also supported as a historical opt-in, contrary to
[RFC 9700 §2.4](https://www.rfc-editor.org/rfc/rfc9700.html#section-2.4)'s MUST NOT use requirement.
The client needs the `password` grant, Token endpoint permission, and applicable scopes. The
Identity bridge's `IResourceOwnerPasswordValidator` checks the password, user admission and
lockout, and rejects users requiring two-factor authentication. Missing validation or a rejected
subject returns `invalid_grant`. This grant can issue an access token and, with `offline_access`,
a refresh token; it does not issue an ID token or host cookie.

The default code and refresh options apply the checks below. Each override is independent; enabling
a historical response type leaves these defaults intact. Choose an override only for a deployment
that accepts the resulting risk.

| Override | Changed behavior |
| --- | --- |
| `RelaxPkce()` | Allows an authorize request without a challenge. An exchange must still satisfy any challenge bound to the code. |
| `RelaxPkceS256()` | Also permits the `plain` method; the server still matches the verifier to the stored challenge. |
| `RelaxPkceDowngradeProtection()` | Stops rejecting a submitted verifier solely because the original request had no challenge. |
| `RelaxCodeSingleUse()` | Skips the code's atomic redemption. Client, redirect, stored status and expiry checks remain. |
| `RelaxNonce()` | Stops requiring a `nonce` on front-channel `id_token` responses. A nonce supplied by the client still reaches ID-token issuance. |
| `RelaxResponseModeSafety()` | Removes the advisor's ban on `query` for token-bearing responses. Server and client response-type admission and the allowed-mode check still apply. |
| `RelaxRefreshTokenRotation()` | Stops automatically redeeming the presented refresh token on exchange. Grant expiry and family checks still apply; for public clients, preserve rotation or sender constraint under RFC 9700 §2.2.2. |

At `/Connect/Authorize`, omitted `response_mode` defaults to `query` for `code` and `none`, and to
`fragment` for `token`, `id_token`, and every hybrid combination, per
[OAuth 2.0 Multiple Response Type Encoding Practices §§2–5](https://openid.net/specs/oauth-v2-multiple-response-types-1_0.html).
An explicit mode must belong to `AllowedResponseModes`. An unsupported explicit mode or an omitted
mode whose protocol default is disallowed produces a parameter-free HTTP 400. After request
normalization and redirect validation, callbacks use the effective mode. A token-bearing response
explicitly requesting `query` fails the default safety check, which sends the error in `fragment`;
it never delivers the tokens in the query by default.

`UseClaimsParameter()` installs the `claims` advisor and the essential-claim checks on approval.
Grant-profile selection does not activate it. PAR failures return direct JSON errors even when an
advisor also serves the authorize endpoint. Location-bound authorization details in introspection
are restricted to the intersection of the token's verified audiences and the caller's resource
audiences.

`UseAuthorizationCodeFlow` and `UseRefreshTokenFlow` accept optional `Action<CodeFlowOptions>` /
`Action<RefreshTokenFlowOptions>` configurators. `TokenFeature` is shared: any grant that lands on
`/Connect/Token` pulls it in.

`POST /Connect/Token` selects a keyed `IGrantHandler` by `grant_type`. Built-in grants that admit a
client check the applicable token-request advisors against that client and the presented request.
`AuthorizationSignInService` then uses persisted subject provenance for continuations, or asks
`IGrantSubjectClassifier` for new grants. The default classifies a JWT bearer assertion with
`sub == client_id` as an application assertion; a different non-empty subject is an end user.
For a classified end user with a non-empty subject, an installed `ISubjectProvider` must accept that
subject before claims and token publication. The Identity bridge rejects a missing or inactive user.
This issuance check does not by itself revoke credentials already issued.

| Advisor                                 | Checks                                                      |
| --------------------------------------- | ----------------------------------------------------------- |
| `AdviceRequestEndpointPermission<TApp>` | The client holds the `e:/Connect/Token` permission          |
| `AdviceRequestGrantPermission<TApp>`    | The client's registered `grant_types` list the requested grant type |
| `AdviceRequestScopeValidation<TApp>`    | Requested scopes are within the client's registered `scope`         |

### Token exchange profiles

`UseTokenExchange()` routes RFC 8693 exchanges to keyed `ITokenExchangeHandler<TApp>`
registrations. The router resolves the exact `subject_token_type|requested_token_type` composite
key first. The subject-only key applies when `requested_token_type` is absent or one of the
standard RFC 8693 §3 types. A custom `requested_token_type` requires its exact composite
registration; without one the exchange fails with `invalid_request` naming
`requested_token_type`. When the requested type is absent or standard and no eligible profile
exists, the error names `subject_token_type`. Hosts add profiles by registering their own keyed handlers, and each
handler validates its subject, actor, audience, resource, and scope inputs before producing the
response. Installing the feature advertises the grant type in the discovery document.

Repeated `audience` and `resource` parameters bind to collections and reach the selected profile.
Native SSO requires exactly one audience equal to the issuer; other profiles own their target rules.

### Native SSO issuance

`UseNativeSingleSignOn()` installs the device-secret token-exchange profile. See
[issuance mechanics](authorization-token-lifecycle.md#native-sso-issuance) and
[session authority](authorization-token-lifecycle.md#native-sso-session-authority).

### Encrypted ID tokens

Register `id_token_encrypted_response_alg` with a client `jwks` or `jwks_uri` encryption public key to receive Nested JWT ID tokens. `id_token_encrypted_response_enc` defaults to `A128CBC-HS256` when omitted; specifying it without `alg` fails registration. The server completes the signed JWT, including `nonce` and applicable token hashes, and then encrypts it. The client decrypts with the corresponding private key and validates the inner signature and claims. Missing or incompatible client keys and unsupported algorithms fail issuance without returning the signed plaintext token. Server access-token encryption keys are not used for this recipient operation. Discovery advertises the supported ID-token JWE algorithms.

### Signed, encrypted, and external request objects

`UseJwtSecuredAuthorizationRequests()` configures accepted JWS algorithms through
`JwtSecuredAuthorizationRequestsOptions.SigningAlgorithms`. Its `EncryptionAlgorithms` and
`ContentEncryptionAlgorithms` collections enable signed-then-encrypted nested JARs. Client metadata
`request_object_encryption_alg` and `request_object_encryption_enc` narrows that policy for each
application. When only `request_object_encryption_alg` is registered, the OIDC default
`request_object_encryption_enc` is `A128CBC-HS256`; supplying `enc` without `alg` or selecting an
unconfigured algorithm fails registration with `invalid_client_metadata`. Discovery advertises
content-encryption values and only those key-management algorithms that have a valid, usable issuer
encryption key. Decryption accepts current and retained issuer keys, then passes the recovered JWS
through the existing signature and claim validation. JWE authentication, algorithm, and inner-signature
failures return `invalid_request_object`.

[RFC 9101 signed JAR](https://www.rfc-editor.org/rfc/rfc9101.html#section-4) is distinct from the
OIDC-compatible unsigned option. The reader accepts `alg=none` only at the authorization
endpoint, for an object carrying `openid`, when `none` is in the configured algorithm set,
no global or client signing requirement applies, and any registered signing algorithm allows
`none`. PAR submission does not accept unsigned objects. Set `JwtSecuredAuthorizationRequestsOptions.RequireForAllClients` for mandatory signed objects.

`UseExternalRequestObjects()` supplies `IExternalRequestObjectResolver`. Install both the
authorize endpoint and `UseJwtSecuredAuthorizationRequests()` for the built-in retrieval and
request-object pipeline. `ExternalRequestObjectOptions.Timeout`, `MaximumResponseBytes`
(default 64 KiB; `null` disables the byte limit), and `CacheLifetime` configure retrieval.
The default resolver compares the complete original URI with the client’s `request_uris`
using an ordinal exact match. It accepts absolute HTTPS URIs by default and HTTP only when
`AllowHttpUris` is selected. Redirects and non-success responses fail retrieval. Cached
bodies are scoped by client, metadata `Timestamp`, and complete URI.

An optional fragment must be the canonical, unpadded base64url encoding of the retrieved
body’s 32-byte SHA-256 digest. The server strips the fragment from the fetch, rejects an
invalid commitment or mismatched body, and passes the result to the same request-object reader.
The URI prefix for a local PAR handle bypasses external retrieval and exact URI registration.
When PAR is mandatory globally or for the client, an external URI cannot substitute for
a PAR handle. Discovery reports `request_uri_parameter_supported=false` without local PAR
or effective external retrieval; either can make it true. Registered external retrieval
sets `require_request_uri_registration`; that restriction does not apply to server-issued
PAR handles. With global mandatory PAR, discovery reports direct `request` support as false
when the request-object advisor is active and does not advertise external registration.

`RequestObjectReader` validates optional `exp` and `nbf` NumericDate claims before merging request
parameters. The check applies to signed objects and to unsigned objects permitted by the signing
policy. A one-minute clock tolerance applies: `exp <= now - 60 seconds`,
`nbf > now + 60 seconds`, or `nbf > exp` produces `invalid_request_object`. Present values must
be JSON numbers within the supported date range; malformed values are rejected rather than treated
as absent. Fractional seconds are retained for comparison.

PAR restores the original Request Object and runs the reader again during authorization, so a
still-valid PAR handle does not extend the JWT's lifetime. These checks implement the optional
claim semantics in [RFC 7519 §§4.1.4–4.1.5](https://www.rfc-editor.org/rfc/rfc7519.html#section-4.1.4);
they do not require `exp`, `nbf`, or `jti` to be present.

### Token lifecycle reference

See [Authorization Token Lifecycle](authorization-token-lifecycle.md) for token timestamps and
refresh bounds, refresh-family fencing, registration access-token rotation, Native SSO session
authority, and persisted authentication events and credential-slot identity.

### Application lifecycle transactions

An applied application deletion stages cleanup of its canonical-reference security materials,
authorization grants, pairwise mappings and tokens, including session participants and inactive rows.
An applied update that persists a non-null `DeleteTime` on a custom `ISoftDelete` application invokes
the same cleanup. Shared issuer keys, users, OP sessions, refresh-family markers and other
applications are outside this cascade. The base application has no disable state; hosts own any
additional disable policy.

`ApplicationResourceMutation<TApplication,TAuthorization,TSubjectMapping,TSecurity,TToken>` owns
writes through `IResourceMutation<TApp>`. It stages the primary mutation first and only cleans up
after an applied delete or an applied update persisting a custom entity's soft deletion. The
default mapping cleanup runs when its repository is registered. Dependent operations join the same
transaction; the repositories must use a compatible provider and context. Direct repository writes
bypass this policy.

Protocol publication passes a `beforeCommit` participant to the token store. The manager joins
that store's transaction and reads each referenced application and grant, rejecting missing or
soft-deleted rows. The liveness check does not update Application timestamps or ETags. A custom
store must invoke the participant within its atomic transaction; low-level store calls without a
participant do not run the manager's checks.

Canonical names remain reusable after reconstruction; relationships contain no incarnation UID.

Sources: `src/Schemata.Authorization.Foundation/Mutations/ApplicationResourceMutation.cs` and
`src/Schemata.Authorization.Foundation/Managers/SchemataApplicationManager.cs`.

### OAuth and OpenID Connect grant profiles

Authorized `openid` selects OpenID Connect; other authorized scopes select OAuth. Continuations
inherit the selected profile. See [grant profiles and session state](authorization-token-lifecycle.md#oauth-and-openid-connect-grant-profiles)
for claim eligibility, narrowing, and the `session_state` carrier.

## Advisor families

Advisor chains use `TryAddEnumerable`. Claims and destination advisors receive `AuthorizationClaimContext`
for grant evidence, DPoP, requested claims, and handled output; refresh publication keeps its predecessor local.

| Interface                                                                                                                                                                        | Generic params     | Role                                                        | Built-ins                                                                                                                                                                                                                                                                                                        |
| -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------------ | ----------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `IDiscoveryAdvisor`                                                                                                                                                              | —                  | Populate the discovery document                             | `AdviceDiscoveryBase`, `AdviceDiscoveryClientAuthentication`, and `AdviceDiscoveryAcrValues` plus one per flow (`AdviceDiscoveryCodeFlow`, `AdviceDiscoveryRefreshToken`, `AdviceDiscoveryDeviceFlow`, `AdviceDiscoveryIntrospection`, `AdviceDiscoveryRevocation`, `AdviceDiscoveryUserInfo`, `AdviceDiscoveryEndSession`, …) |
| `IClaimsAdvisor`                                                                                                                                                                 | —                  | Enrich the principal before token issuance                  | `AdviceClaimsAudience`, `AdviceClaimsAuthenticationContext`, `AdviceClaimsPairwise<TApp>` (pairwise flow feature), and `AdviceClaimsSubject` (Identity bridge)                                                                                                                                                         |
| `IDestinationAdvisor`                                                                                                                                                            | —                  | Route each claim to access token, ID token, and/or UserInfo | `AdviceDestinationSubject`, `Advice{Profile,Email,Phone,Address,Role}ClaimDestination`                                                                                                                                                                                                                           |
| `ITokenRequestAdvisor<TApp>`                                                                                                                                                     | `TApp`             | Validate the token request                                  | `AdviceRequestEndpointPermission`, `AdviceRequestGrantPermission`, `AdviceRequestScopeValidation`                                                                                                                                                                                                                |
| `IAuthorizeAdvisor<TApp>`                                                                                                                                                        | `TApp`             | Validate the authorize request                              | `AdviceAuthorizeClientAndRedirect`, `AdviceAuthorizeEndpointPermission`, `AdviceAuthorizeGrantPermission`, `AdviceAuthorizeGrantProfile`, `AdviceAuthorizePkce`, `AdviceAuthorizeNonce`, `AdviceAuthorizePrompt`, `AdviceAuthorizeResponseMode`, `AdviceAuthorizeConsent`, `AdviceAuthorizeAutoApproveSignIn` |
| `ICodeExchangeAdvisor` / `IRefreshTokenAdvisor` / `IIntrospectionAdvisor` / `IRevocationAdvisor` / `IUserInfoAdvisor` / `IDeviceAuthorizeAdvisor` / `IDeviceCodeExchangeAdvisor` | `TApp` | Validate each endpoint's request                            | `AdviceCodeExchange*`, `AdviceRefreshTokenValidation`, `AdviceIntrospection*`, `AdviceRevocation*`, `AdviceUserInfoEndUserRequirement`, `AdviceDevice*`                                                                                                                                                           |
Authorize/PAR advisors share explicit `AuthorizeContext` stage and continuation data; executable flow features own endpoint `Actions`.

## Permissions

A client's endpoint capabilities are a list of permission strings on `SchemataApplication.Permissions`,
prefixed per `AuthorizationConstants.PermissionPrefixes`:

| Prefix | Constant   | Example                                    |
| ------ | ---------- | ------------------------------------------ |
| `e:`   | `Endpoint` | `e:/Connect/Token`, `e:/Connect/Authorize` |

`IApplicationManager<TApp>.HasPermissionAsync(app, permission, ct)` is the lookup the endpoint
permission advisors use. Grant-type, response-type, and scope admission read the typed `GrantTypes`,
`ResponseTypes`, and `Scope` fields — the same metadata dynamic registration writes and native
managers read — through `HasGrantTypeAsync`, `HasResponseTypeAsync` (component
order-insensitive), and `HasScopeAsync`. `Permissions` contains administrator-assigned endpoint
policy. PKCE policy comes from `CodeFlowOptions`; consent policy is resolved per request through
`IConsentModelProvider`, whose Foundation default is `ExplicitConsentModelProvider`.

## Audience and application bindings

`SchemataApplication.Name` is the consumer-owned resource identifier, independent of the OAuth
`ClientId`. Its canonical name follows `applications/{application}` using `Name`, so a client with
`ClientId = "test-client"` and `Name = "client-resource"` is referenced as
`applications/client-resource`. Client lookup continues to use `ClientId`.

Dynamic registration assigns a protocol `ClientId`, then creates the application through its
repository pipeline. It uses the created application's `CanonicalName` for credential parents and
registration-token bindings after the consumer naming advisor has run. It does not derive those
references by interpolating `ClientId`.

The implementations are `src/Schemata.Authorization.Skeleton/Entities/SchemataApplication.cs`,
`src/Schemata.Authorization.Foundation/Managers/SchemataApplicationManager.cs`, and
`src/Schemata.Authorization.Foundation/Handlers/RegisterHandler.cs`.

`AdviceClaimsAudience` preserves an explicit `aud` claim set. Otherwise, it mints the access-token
audiences, each pre-tagged with a single destination so the destination split routes them without
further handling: the access token carries one `aud` per adopted resource indicator or
the non-blank `DefaultResource`, falling back to `Issuer` ([RFC 8707 §2](https://www.rfc-editor.org/rfc/rfc8707.html#section-2);
[RFC 9068 §2.2](https://www.rfc-editor.org/rfc/rfc9068.html#section-2.2)). The ID-token
audience is a separate, client-owned fact: `aud = client_id` (OIDC Core §2) is minted whenever no
audience already reaching the ID-token destination carries that value, including beside explicit
access-only audiences; it is skipped when the claim set holds no client. A blank `DefaultResource`
and `Issuer` leave the access-token audience unset.

`SchemataToken.Application` and `SchemataAuthorization.Application` persist the canonical
application reference. Code exchange and refresh reject credentials bound to a different
application. The token's `Authorization` field carries the canonical grant reference.
Bearer validation checks the access token's `aud` against `ResourceAudiences`, or the default resource
and issuer when the configured list is null or empty (RFC 9068 §4). A token without a matching
audience is rejected.
By default validation reads the stored row, including its current status. `UseStatelessJwtValidation()`
accepts only signed access JWTs; pair it with `AccessTokenFormat = Jwt`. It still resolves the
client and validates DPoP when used, but does not check token-row revocation. See
[token validation and revocation](authorization-token-lifecycle.md#access-token-validation-and-revocation).

## Managers

The managers are open-generic over their entity type and take a `CancellationToken` on every
method. Key lookups:

- `IApplicationManager<TApp>`: `FindByClientIdAsync`, `ValidateRedirectUriAsync`,
  `ValidatePostLogoutRedirectUriAsync`, `HasPermissionAsync`, and the `Set*` property helpers.
- `IScopeManager<TScope>`: `FindByNameAsync`, `ListAsync`.
- `IAuthorizationManager<TAuth>`: `CreateAsync` and lifecycle queries.
- `ITokenStore<TToken>`: OAuth row queries and state (`FindByReferenceIdAsync`,
  `FindByNameAsync`, `ListByParentAsync`, `ListBySessionAsync`, `CreateAsync`, `TryRedeemAsync`,
  `RevokeAsync`, `RevokeByAuthorizationAsync`, `RevokeBySessionAsync`, `PruneAsync(ct)`) plus
  key-value slot operations (`GetAsync`, `GetOrCreateAsync`, `SetAsync`, `RemoveAsync`). The
  plain slot resolves to the repository-backed store; the `nonce`, `jti`, and `rate-slot` keyed
  slots resolve to the cache-backed store. Resolving an unknown keyed store fails.

Default Application, Scope and Authorization managers resolve a fresh read repository from their
actual scoped service provider for each operation. Lazy lists keep that repository alive until
enumeration ends. A detached update followed by another read through the same manager observes
committed metadata and its current concurrency stamp. Identity User and Role stores use the same
operation-local primary-entity read boundary.


Client credentials and assertion keys live in security rows addressed through `SecurityParents`
(`Application(app)` returns the created application's `CanonicalName`; `Issuer(issuer)` returns the
issuer URI) and read through `ISecurityStore<TSecurity>`, which `UseSecurity()` registers. The shared
`ClientSecretValidator` verifies the presented secret against the client's newest valid
`password` row (`usage=authentication`) with `ISecretVerifier`; registration replacement uses the same
verifier with the exact stored row returned by `ISecurityStore.ListByParentAsync`. `client_secret_jwt`
reads `secret` rows; `private_key_jwt` loads JOSE material from `jwk`, `jwks`, and `jwks-uri` rows
through `ToKeyMaterialAsync`, adapted by `SecurityKeyAdapter`.

Dynamic registration provisions a usable symmetric `secret` row for `client_secret_jwt` and
returns that credential to the client. Its registered `token_endpoint_auth_signing_alg` restricts
accepted assertions; password-authentication rows remain hashed. ID-token issuance defaults
`id_token_signed_response_alg` to RS256, independently of the issuer's primary signing algorithm.
Replacement rejects changing a secret-bearing registration to `client_secret_jwt` and changing
from HMAC assertions to Basic or POST authentication. Provision a new client when changing between
raw HMAC material and password-hash credentials.

Protected UserInfo uses the client's registered signing algorithm and current recipient JWKS
material. Recipient keys must allow encryption and the selected algorithm; revoked key rows are
excluded. An encryption `alg` without `enc` uses A128CBC-HS256. Boolean, numeric, array and object
claims retain their JSON types in plain and protected responses.

`ClientAuthenticationService` admits a grant on the mechanism the request actually presented — a
Basic header, a POSTed `client_secret`, a jwt-bearer `client_assertion`, or identification by
`client_id` alone — and runs only that method's authenticator; two genuinely presented credentials
are rejected, `invalid_request` for the generic RFC 6749 §3.2.1 case and assertion-specific
`invalid_client` when a client assertion is among them (RFC 7521 §4.2.1). A `none` identification locates the public client but is not proof of a
credential: the `client_credentials` grant rejects it because RFC 6749 §4.4.2 requires an
authenticated confidential client.

The device authorization, introspection, and revocation endpoints bind `client_assertion` and
`client_assertion_type` with `client_id`/`client_secret` and forward all four fields to
`ClientAuthenticationService`, so registered `client_secret_jwt` and `private_key_jwt` clients
authenticate at these endpoints under the same registered-method and signing-algorithm selection
as at the token endpoint. The assertion channel accepts the issuer and the token endpoint URL as
audiences at every endpoint (RFC 7523 §3), and the pushed authorization request endpoint already
accepts its own URL (RFC 9126 §2). In the same way, each of these three endpoints publishes its
own URL (`{issuer}/Connect/Device`, `{issuer}/Connect/Introspect`, or `{issuer}/Connect/Revoke`)
as the explicit `endpointAudience` argument to client authentication. Each invocation retains its
own audience set; the assertion channel reads no ambient endpoint state.

The repository does not provide transparent at-rest encryption. Password authentication rows hold
hashes; protect raw signing keys, symmetric assertion keys and token material in persistence.


## Background jobs

Token cleanup runs through the Scheduling job model. The core feature registers
`TokenCleanupJob<TToken>` through `services.AddScheduledJob<TokenCleanupJob<TToken>>()` (transient
registration plus a known-only job entry) and adds a `JobRegistration` to
`SchemataSchedulingOptions.Jobs` with a
`CronSchedule("0 * * * *")` — hourly at minute 0. That extension is the registration helper for
feature authors; application code registers jobs through `WithJob<T>()`. The job calls
`ITokenStore<TToken>.PruneAsync`, and the store owns its clock. This needs
`SchemataSchedulingFeature` and a registered token repository.

`UseBackChannelLogout()` installs the built-in signed-only notifier and on-demand
`BackChannelLogoutJob<TSecurity>`. Combine it with Scheduling (`IScheduler`) and the
[logout flow](#protocol-requirement-matrix). Without Scheduling, the notifier skips delivery
and discovery omits both back-channel support fields. Clients configured for encrypted ID
tokens are skipped by the built-in notifier; register a custom `ILogoutNotifier` to deliver
encrypted Logout Tokens where required.

The notifier snapshots the recipient URI, audience, subject, session and registered ID-token
signing algorithm. It submits one job per relying party. A rejected submission causes an HTTP
500 `server_error` without the RP redirect. An accepted submission can precede RP receipt; the
logout response is not a delivery acknowledgment. The job signs a short-lived `logout+jwt`
at execution time and POSTs it form-urlencoded as `logout_token`. Non-success delivery is a
job failure, separate from logout submission.

## Identity bridge

`Schemata.Authorization.Identity` binds `.UseIdentity<TUser>()` on `IAuthorizationBuilder` to the
host's existing Identity installation. The generic authorization builder implements that receiver;
call the bridge after entity-specific flow methods or retain the original builder for further setup.
`TUser` derives from `SchemataUser`. Registration selects `IdentitySubjectProvider<TUser>` explicitly,
independently of validator descriptors and registration order.

`SchemataAuthorizationIdentityFeature<TUser>` runs at priority 440,100,000 after the Authorization
and Identity features. It registers the subject provider, `AdviceClaimsSubject`, and owned-session
integration. The provider projects `sub`, `preferred_username`, `email` (+`email_verified`),
`phone_number` (+`phone_number_verified`), `nickname`, and `role` claims from the selected user.

The bridge registers `OpSessionIdentityObserver` as an `IHostSignInObserver`. At host sign-in it
stamps the canonical session identifier on the ticket under the configured `SessionIdClaimType`.
At ordinary Identity sign-out it resolves the subject and session from the host principal and runs
the same `IOpLogoutService` orchestrator before the controller performs its final scheme sign-outs.
The bridge may clear its owned application ticket while invalidating the session. When the
orchestrator prepared front-channel logout URIs, the observer returns the rendered logout page and
the host answers the sign-out request with that page after the final sign-outs; otherwise sign-out
returns no content. At most one observer may supply a response, and conflicting responses fail the
sign-out. An observer failure stops the controller's remaining final sign-outs, while observer-owned
ticket clearing and completed effects such as session invalidation or dispatched notifications are
not rolled back. The observer contract lives in
`Schemata.Identity.Skeleton`, so Identity carries no Authorization dependency; without the bridge a
host signs out standalone.

## Entity types

All entities use `Guid Uid` as the primary key and carry `[PrimaryKey(nameof(Uid))]`:

| Entity                  | Table                    | Canonical name                   | Notable properties                                                                                                                                      |
| ----------------------- | ------------------------ | -------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `SchemataApplication`   | `SchemataApplications`   | `applications/{application}`     | `Name` (resource identifier), `ClientId` (independent protocol identifier), `GrantTypes`, `ResponseTypes`, `Scope`, `TokenEndpointAuthMethod`, `IdTokenSignedResponseAlg`, `RedirectUris`, `PostLogoutRedirectUris`, `Permissions`, `BackChannelLogoutUri`, `BackChannelLogoutSessionRequired`, `RequirePushedAuthorizationRequests`, `RequestObjectSigningAlg`, `RequireSignedRequestObject`, `AuthorizationDetailsTypes`, `DpopBoundAccessTokens` |
| `SchemataAuthorization` | `SchemataAuthorizations` | `authorizations/{authorization}` | `Application` (canonical reference), `Subject`, `Type`, `Status`, `Scopes`, `CodeChallengeMethod`                                                        |
| `SchemataScope`         | `SchemataScopes`         | `scopes/{scope}`                 | `Name`, `Resources`                                                                                                                                     |
| `SchemataToken`         | `SchemataTokens`         | `tokens/{token}`                 | `Name` (resource identifier), `Key` (semantic slot identifier), `Parent` (subject reference), `Application` and `Authorization` (canonical references), `Provider`, `SessionId`, `Type`, `Status`, `Format`, `ReferenceId`, `Payload`, `Value` (slot payload), `ExpireTime`; defined in `Schemata.Security.Skeleton` |
| `SchemataSubjectMapping` | `SchemataSubjectMappings` | `subjectMappings/{subjectMapping}` | `Application` (canonical reference), `Subject`, `PairwiseSubject`, `SectorHost` |
| `SchemataSecurity`      | `SchemataSecurities`     | `securities/{security}`          | `Name` (resource identifier), `Key` (credential label), `Parent` (host-resource canonical name or issuer URI), `Kind`, `Algorithm`, `Usage`, `Kid`, `Value` (plaintext material), `Status`; defined in `Schemata.Security.Skeleton` |

For slot keys, credential labels and their indexes, see
[token and security resource identity](authorization-token-lifecycle.md#token-and-security-resource-identity).

### Canonical logout target and approval

`EndSessionHandler` validates signature, issuer and client, translates pairwise subjects, then calls
`IOpSessionService.ResolveLogoutAsync`. Installed `IOpSessionStore.ReadLogoutAsync` adapters run in
`Order` and combine proof for one `LogoutSessionTarget` whose `Application` is the canonical RP.
`MatchesCurrent` and `HasRecentEvidence` describe operation proof: a live RP credential plus host
or online authority. Application adapters supply recent proof; participants identify notification recipients.

An expired hint can select a proved current target; a request without current-target proof requires
confirmation. A cookieless request retains the validated RP target. A different-user request drops
the RP redirect authority. Approval must match the captured canonical subject and resolved SID;
an unchanged subject-only ticket can still confirm while its resolved SID remains null.
`InteractionUri` is required when confirmation is needed. Post-logout redirects match exactly and
only carry state after logout finishes; an unregistered redirect does not prevent logout.
The hint validator uses issuer key material, so a client-encrypted ID token is not generally usable
as a hint. A request without a hint can identify its RP by `client_id` and follow confirmation.
See [RP-Initiated Logout §§2–3](https://openid.net/specs/openid-connect-rpinitiated-1_0.html#RPLogout).

`IOpLogoutService` is the single logout owner, shared by the RP-Initiated Logout endpoint and the
Identity sign-out bridge. The orchestrator is protocol-independent: it consumes a principal plus
subject/session identifiers and returns the front-channel URIs for the endpoint or host bridge to
render. When the caller supplies only a subject, it first resolves one canonical session identifier
from the host/browser adapters, then uses that same target for recipient preparation, invalidation,
notification dispatch, and participation retirement. It prepares every registered notifier's
relying-party recipients and messages, invalidates the canonical OP session (Identity, browser,
online-authority, and custom adapters run in order and aggregate independent failures after every
applicable cleanup is attempted), dispatches the notifications, and retires the targeted
participation facts. A failed invalidation closes the logout with `server_error` before dispatch or
retirement run; a failed dispatch aborts retirement so the participation rows survive for a later
retry.

Relying-party participation is an explicit token-store fact recorded per subject, session, and
application through `ITokenStore.EnlistParticipantAsync` in the publication unit of work. OIDC
`id_token`-only and `none` callbacks with a subject, session and application commit the fact and
application lifecycle check even when they publish no credential rows. Existing valid facts are
reused. A participant add or revalidation blocked by a
repository advisor fails publication with `FAILED_PRECONDITION`. OAuth grants do not participate.
Notifiers read the participation rows independently of credential expiry and revocation. The
publication owner is `src/Schemata.Authorization.Foundation/Services/AuthorizationSignInService.cs`;
the staging method is `EnlistParticipantAsync` in the repository token store. See
[Native SSO session authority](authorization-token-lifecycle.md#native-sso-session-authority) for
the distinction between online and offline grants.

For client-side setup, see [browser client validation](../cookbook/oidc-server.md#browser-client-validation).

## SchemataAuthorizationOptions

Signing and encryption key material is served from security rows under the issuer, and client
secrets live in rows under each application (see Managers). Lifetimes and formats have defaults:

| Property                                    | Default          | Notes                                                       |
| ------------------------------------------- | ---------------- | ----------------------------------------------------------- |
| `Issuer`                                    | —                | Required (`iss` claim, discovery base URL)                  |
| Issuer signing rows | — | `usage=signing` under the issuer. The newest `valid` row is primary; ID tokens can select another active row by registered algorithm. Valid and retained retired rows verify. |
| Issuer encryption rows | none | `usage=encryption` under the issuer. The newest `valid` row encrypts JWE output; valid and retained retired keys decrypt. JWE issuance requires an active encryption key. |
| `ResourceAudiences` | `null` | Audiences this server accepts for itself when validating presented access tokens as a resource server (RFC 9068 §4); defaults to the non-blank `DefaultResource` and `Issuer` |
| `IntrospectionResourceAudiences` | empty | Maps an introspection caller's `client_id` to the resource identifiers it represents (RFC 7662 §2/§2.1). The policy applies to access tokens only: an access token reports active when a verified `aud` value matches one of the caller's entries (ordinal); a missing or empty entry still authorizes the endpoint but reports every access token inactive. Other token types remain governed by their validity rules. |
| `ContentEncryptionAlgorithm`                | `A256CBC-HS512`  | JWE `enc` for encrypted tokens |
| `AccessTokenFormat`                         | `Jwe`            | `Jwt`, `Jwe`, or `Reference`                                |
| `RefreshTokenFormat`                        | `Reference`      |                                                             |
| `AccessTokenLifetime` / `IdTokenLifetime`   | 1 hour           |                                                             |
| `RefreshTokenLifetime`                      | 14 days          |                                                             |
| `AuthorizationCodeLifetime`                 | 10 minutes       |                                                             |
| `DeviceCodeLifetime` / `DeviceCodeInterval` | 15 minutes / 5 s |                                                             |
| `SubjectType`                               | `Public`         | `Public` or `Pairwise`; pairwise projection requires `UsePairwiseSubjects()` and derives from the application's `SectorIdentifierUri` (or first redirect URI host) and the global `PairwiseSalt`. `PairwiseSubjectTranslator<TApp>` persists canonical-subject-to-pairwise-subject mappings in `SchemataSubjectMapping`. |
| `DeviceVerificationUri`                     | `null`           | Required by the device flow                                 |

| `BearerScheme` / `CodeScheme`               | scheme constants | Authentication scheme names                                 |
| `TokenValidationClockSkew` | 1 minute | Ordinary token and client-assertion timestamp tolerance using the injected `TimeProvider`; DPoP and request-object freshness remain separate. |
| `AcrValuesSupported`                        | empty            | Authentication Context Classes the deployment supports; advertised as the discovery `acr_values_supported` array and omitted while empty |
| `JwtBearerTrustedIssuers`                  | empty            | `jwt-bearer` grant trust anchors (RFC 7523); register each external issuer's public key through `AddJwtBearerTrustedIssuer(issuer, key)` |

Authorization configuration runs through the DI options lifecycle once per options instance.
Authentication scheme registration, the Profile policy, and runtime consumers use the final
`IOptions<SchemataAuthorizationOptions>` value, including `PostConfigure` scheme overrides.

Discovery intersects configured client-authentication methods with installed authenticators and
imports active issuer signing keys before advertising their algorithms. Broken active key material
fails discovery. JWKS publishes the public material of staged, valid and retained retired keys;
staged keys do not sign yet. See [Security key rotation](security.md#key-rotation) for timing and
key status policy.

Native private-use redirect schemes require a period by default (`RequireNativeSchemeDomain`);
set it to `false` only for a deliberate historical registration profile. Claimed HTTPS and loopback
IP redirects retain their existing rules. Native shared secrets identify clients without proving
confidential identity. `AllowHttpLogoutUris` permits HTTP logout targets only for confidential
clients; front-channel targets must also share scheme, host, and port with a registered redirect.
Native post-logout callbacks may use alternate schemes. Public registration JWKS reject private
and symmetric key material on write and readback. `client_uri`, `logo_uri`, `policy_uri`,
and `tos_uri`, including localized variants, must be well-formed absolute HTTP or HTTPS URLs
with a host. Registration checks syntax without fetching those display URLs. Key retrieval
and authorization callbacks each have a separate policy.

`UseDemonstratingProofOfPossession()` installs DPoP. `DPopOptions` configures asymmetric signing
algorithms, the proof time window (30 seconds), the nonce lifetime (5 minutes), and the
`RequireAllClients` policy. A client may also require binding through `DpopBoundAccessTokens`.
Replay markers and nonces require a shared atomic cache in multi-instance deployments.

## Extension points

| Interface                                | Purpose                                                        |
| ---------------------------------------- | -------------------------------------------------------------- |
| `IAuthorizationFlowFeature`              | Add a grant type or endpoint as an ordered flow feature.       |
| `IGrantHandler`                          | Implement a token-endpoint grant.                              |
| `IClaimsAdvisor` / `IDestinationAdvisor` | Add claims and route them to tokens.                           |
| `IDiscoveryAdvisor`                      | Add discovery-document entries.                                |
| `IClientAuthentication<TApp>`            | Add a client authentication method.                            |
| `ISubjectProvider` | Resolve and validate end-user subjects; the Identity bridge supplies its implementation. |
| `IGrantSubjectClassifier` | Classify a new grant's subject as an end user or an application. Persisted classifications govern renewal. |
| `IResourceAuthenticationRequirementProvider` | Choose resource-specific authentication strengths and maximum age from the request. |
| `IAuthenticationContextProvider` | Supply the authentication event used for `acr`, `amr` and `auth_time`. |

Register an `IResourceAuthenticationRequirementProvider` when resources require stronger or more
recent sign-in. After token validation, the resource handler compares the token's `acr` and
`auth_time` against the provider policy. On a `401 insufficient_user_authentication` challenge,
carry the supplied `acr_values` and `max_age` to `/Connect/Authorize`; the authorize stage can
require fresh authentication and approval checks the resulting event. The authorize policy
evaluates each nonblank requested resource, or falls back to the configured default resource
then the issuer. The tightest maximum age applies; nonempty acceptable ACR sets are intersected
by ordinal equality. An empty intersection returns `unmet_authentication_requirements`.
`UseClaimsParameter()`
activates a separate extension for OIDC `claims` requests; the resource step-up provider does not
need it. See [RFC 9470 §§3–6](https://www.rfc-editor.org/rfc/rfc9470.html#section-3).

## Protocol requirement matrix

**Enforced** describes the stated behavior when the owning feature and its default checks are
active. **Extension point** means host code supplies an implementation. **Application
responsibility** means the application or client applies the policy. **Partial** states the
coverage limit. These are requirement-level statements, not whole-protocol compliance claims.
The gRPC column describes these OAuth/OIDC requirements: using an issued token with a separately
configured gRPC API does not supply a gRPC `/Connect` endpoint or HTTP challenge contract.

| Requirement | HTTP | gRPC |
| --- | --- | --- |
| Browser code and access-token location ([RFC 10017 §7.2](https://www.rfc-editor.org/rfc/rfc10017.html#section-7.2), [RFC 9700 §2.1.2](https://www.rfc-editor.org/rfc/rfc9700.html#section-2.1.2)) | **Enforced** for `response_type=code`: tokens stay at the token endpoint. **Partial** across all enabled profiles: historical `token` combinations can return access tokens in the authorization response. | **Not applicable** |
| Historical password grant ([RFC 9700 §2.4](https://www.rfc-editor.org/rfc/rfc9700.html#section-2.4)) | **Partial**: absent by default; the explicit compatibility feature implements a grant the BCP prohibits. | **Not applicable** |
| Repeated parameters ([RFC 6749 §§3.1–3.2](https://www.rfc-editor.org/rfc/rfc6749.html#section-3.1)) | **Partial**: the OAuth binder rejects repeated mapped scalar fields within a query or form, allows collections such as `resource`, and does not treat unknown keys or both collections as one scalar field set. | **Not applicable** |
| Code binding and single use ([RFC 6749 §§4.1.2–4.1.3](https://www.rfc-editor.org/rfc/rfc6749.html#section-4.1.2), [RFC 7636 §4](https://www.rfc-editor.org/rfc/rfc7636.html#section-4), [RFC 9700 §2.1.1](https://www.rfc-editor.org/rfc/rfc9700.html#section-2.1.1)) | **Enforced** by default: client and original redirect binding, S256 PKCE, and atomic code redemption. Replay is rejected and the identified family and grant tokens are revoked. Code redemption and credential publication are distinct transactions. | **Not applicable** |
| Redirect matching ([RFC 8252 §§7.3, 8.3](https://www.rfc-editor.org/rfc/rfc8252.html#section-7.3)) | **Enforced**: absolute URIs match exactly except for the port on the same `http` loopback IP literal. The exception does not cover `localhost`. The matcher rejects fragments and userinfo. | **Not applicable** |
| Authorization response issuer, query and form encoding ([RFC 9207 §§2–3](https://www.rfc-editor.org/rfc/rfc9207.html#section-2), [Multiple Response Types §5](https://openid.net/specs/oauth-v2-multiple-response-types-1_0.html), [Form Post §2](https://openid.net/specs/oauth-v2-form-post-response-mode-1_0.html#FormPostResponseMode)) | **Enforced**: success and error callbacks include `iss`; code defaults to query and can use form POST. **Application responsibility**: validate issuer and request state before exchange. | **Not applicable** |
| Authorization and token errors ([RFC 6749 §5.2](https://www.rfc-editor.org/rfc/rfc6749.html#section-5.2), [OIDC Core §3.1.2.6](https://openid.net/specs/openid-connect-core-1_0.html#AuthError)) | **Partial**: the OAuth exception filter renders protocol errors as JSON or validated callbacks, and uses bare HTTP 400 when no allowed mode can encode the callback. Storage or host exceptions outside that filter are not OAuth error responses. | **Not applicable** |
| Refresh protection and revocation ([RFC 9700 §§2.2.2, 4.14](https://www.rfc-editor.org/rfc/rfc9700.html#section-2.2.2), [RFC 7009 §2](https://www.rfc-editor.org/rfc/rfc7009.html#section-2)) | **Enforced** for the installed default repository-backed flows: rotate in one family transaction and invalidate the family on matching reuse or refresh revocation. Revoking an access token targets that token. Stateless access JWT validation ignores row revocation. | **Not applicable** |
| Introspection authorization and active result ([RFC 7662 §§2.1–2.2](https://www.rfc-editor.org/rfc/rfc7662.html#section-2.1)) | **Partial**: active access-token results require a confidential client with endpoint permission and matching verified audience. Missing or unvalidated token data can return inactive before the permission advisor runs. Audience policy is host configuration. | **Not applicable** |
| Resource indicators and audience ([RFC 8707 §§2–3](https://www.rfc-editor.org/rfc/rfc8707.html#section-2), [RFC 9068 §§2, 4](https://www.rfc-editor.org/rfc/rfc9068.html#section-4)) | **Partial**: the installed indicator feature validates syntax and audiences; code exchange requires the original target set when `resource` is supplied, while RFC 8707 describes subset requests. Refresh can narrow the access-token targets. **Enforced** for JWT validation: the receiver requires a matching audience and checks the verified `at+jwt` type, including the inner token for JWE. | **Not applicable** to `/Connect`; resource-server checks depend on the configured gRPC authentication scheme. |
| Bearer/DPoP challenge and resource step-up ([RFC 6750 §3](https://www.rfc-editor.org/rfc/rfc6750.html#section-3), [RFC 9449 §7](https://www.rfc-editor.org/rfc/rfc9449.html#section-7), [RFC 9470 §§3–6](https://www.rfc-editor.org/rfc/rfc9470.html#section-3)) | **Enforced**: credential failure stages `invalid_token` on the presented scheme. **Extension point**: the host's requirement provider decides if validated `acr` and `auth_time` suffice; authorization and approval apply the policy to the resulting sign-in event. | **Not applicable** to the HTTP `WWW-Authenticate` exchange. |
| DPoP proofs and key binding ([RFC 9449 §§4, 8–10](https://www.rfc-editor.org/rfc/rfc9449.html#section-4)) | **Enforced** with DPoP installed: reject duplicate or malformed DPoP headers, validate proof and nonce, enforce key-bound token presentation, and validate PAR proof binding against `dpop_jkt`. **Application responsibility**: share the atomic cache across server instances. | **Not applicable** to `/Connect` proof endpoints. |
| OIDC ID-token audience and relying-party validation ([OIDC Core §§2, 3.1.3.7](https://openid.net/specs/openid-connect-core-1_0.html#IDTokenValidation)) | **Enforced**: ID-token issuance includes the client audience. **Application responsibility**: the client verifies the ID token and its authentication request binding, including nonce when sent. | **Not applicable** |
| UserInfo and claims ([OIDC Core §§5.3, 5.5](https://openid.net/specs/openid-connect-core-1_0.html#UserInfo)) | **Enforced** for installed UserInfo and claims capabilities: end-user admission, supported claims parameters, signed/encrypted output by client metadata and essential ACR checking. End-user OAuth UserInfo without `openid` is a Schemata extension. | **Not applicable** |
| JWT assertion authentication and grant ([RFC 7523 §§2–3](https://www.rfc-editor.org/rfc/rfc7523.html#section-2)) | **Enforced** when installed: select the registered assertion authenticator; the JWT bearer grant requires an issuer key registered in `JwtBearerTrustedIssuers`. | **Not applicable** |
| Pushed authorization and request objects ([RFC 9126 §2](https://www.rfc-editor.org/rfc/rfc9126.html#section-2), [RFC 9101 §§5–6](https://www.rfc-editor.org/rfc/rfc9101.html#section-5)) | **Enforced** for POST PAR and bound handle redemption when installed. **Partial** across Request Object policies: signed and configured nested objects are supported, while the optional unsigned-object policy is outside the signed JAR profile. | **Not applicable** |
| Rich authorization details ([RFC 9396 §§6–7, 9–10](https://www.rfc-editor.org/rfc/rfc9396.html#section-6)) | **Enforced** when installed: registration and grant restrict detail types, and issued responses project the accepted set. **Extension point**: a descriptor supplies the semantics for narrowing its detail type. | **Not applicable** |
| Dynamic registration ([OIDC Registration §§2–3](https://openid.net/specs/openid-connect-registration-1_0.html#ClientMetadata), [RFC 7591 §2.3](https://www.rfc-editor.org/rfc/rfc7591.html#section-2.3), [RFC 7592 §2](https://www.rfc-editor.org/rfc/rfc7592.html#section-2)) | **Enforced** for enabled verbs: create returns 201, a registration token and management URI; management uses the bound token and PUT replaces writable metadata. **Extension point**: supply the validators for initial access and trusted software statements. See [registration access token rotation](authorization-token-lifecycle.md#registration-access-token-rotation) for the update boundary. | **Not applicable** |
| Key confidentiality ([RFC 7517 §9.2](https://www.rfc-editor.org/rfc/rfc7517.html#section-9.2)) | **Enforced** at the JWKS endpoint: `JwksHandler` projects public components only and omits symmetric encryption keys. | **Not applicable** |
| Signing keys in the published set ([OIDC Discovery §3](https://openid.net/specs/openid-connect-discovery-1_0.html#ProviderMetadata)) | **Partial**. Staged, valid and retained retired keys can publish with `use` set to `sig` or `enc`. Any symmetric signing key in the selected set causes the handler to return an empty `keys` array, even alongside asymmetric signing keys. | **Not applicable** |
| Key selection during rotation ([RFC 7517 §4.5](https://www.rfc-editor.org/rfc/rfc7517.html#section-4.5)) | **Application responsibility**. Use distinct `kid` values for different keys and coordinate rotation with relying-party cache lifetimes. | **Not applicable** |
| Framing and CORS ([RFC 9700 §§2.6, 4.16](https://www.rfc-editor.org/rfc/rfc9700.html#section-4.16)) | **Enforced** defaults on Connect MVC pages: `X-Frame-Options: DENY` and `frame-ancestors 'none'`. The check-session iframe overrides those headers intentionally. **Application responsibility**: application pages, overrides and cross-origin request policy, including keeping the authorize endpoint out of CORS. | **Not applicable** |
| OP session management ([OIDC Session Management §3](https://openid.net/specs/openid-connect-session-1_0.html#ChangeNotification)) | **Enforced** when installed and OP state is available: emit `session_state` and validate iframe messages against registered origins. **Application responsibility**: embed and validate messages, and account for browser storage policy. | **Not applicable** |
| Logout ([RP-Initiated Logout §§2–3](https://openid.net/specs/openid-connect-rpinitiated-1_0.html#RPLogout), [Front-Channel Logout §2](https://openid.net/specs/openid-connect-frontchannel-1_0.html#OPLogout), [Back-Channel Logout §2.4](https://openid.net/specs/openid-connect-backchannel-1_0.html#LogoutToken)) | **Enforced** for installed capabilities: exact registered redirect, session invalidation before notification dispatch, paired `iss`/`sid` in front-channel requests when a SID is available, and signed `logout+jwt` messages when Scheduling is configured. **Partial** for encrypted clients: the built-in notifier is signed-only and the server does not decrypt hints encrypted to an RP-only key. | **Not applicable** |

Source owners: `Binding/OAuth{FormBinder,QueryBinder,BinderHelpers}.cs`, `Controllers/ConnectController*.cs`,
`Filters/{OAuthExceptionFilter,NoCacheResponseAttribute,CheckSessionFrameAttribute}.cs`,
`Managers/RedirectUriMatcher.cs`, `Services/AuthorizationSignInService.cs`,
`Handlers/{DiscoveryHandler,JwksHandler,IntrospectionHandler,RegisterHandler,EndSessionHandler}.cs`,
and their registered advisors in `src/Schemata.Authorization.Foundation`.

### OP session identity binding

`IOpSessionService` resolves one canonical session identifier from collected evidence: a verified
host ticket (the principal's `sid` claim) outranks every other source, and a fresh identifier is
minted only under an authenticated issuance basis — an anonymous OAuth request, a raw auxiliary
cookie, or a synthetic bearer principal alone never establishes an OP session. The browser
mirror cookie is bound to the subject it was persisted for: same-user re-login keeps the
observable OP state stable, while an account switch (A to B) never reuses the previous account's
session and rotates the OP user-agent state. Clearing records the cleared state for the current
request, so subsequent issuance in the same request cannot resurrect the cleared identifier.
Token-endpoint grants keep their validated lineage from the request properties; the session
service is only consulted at the interactive login callback.

## Profile-specific interoperability evidence

The following entries identify in-repository assertions, not certification or results from
independent clients. Real-browser and external RP conformance have not been verified.

| Profile | In-repository scenario | Application responsibility and verification limit |
| --- | --- | --- |
| Public Code + PKCE | `BrowserProfileHostShould` checks S256 metadata, missing-PKCE denial, query and `form_post` code callbacks, origin headers, and a DPoP nonce retry. `DcrNoneClientFlowShould` checks public code exchange and refresh without a secret. | Register the redirect, supply login and consent, and validate issuer, state, nonce and tokens. See the [browser recipe](../cookbook/oidc-server.md#browser-verification-scope) for the pending browser checks. |
| Confidential clients | `ClientAssertionEndpointHttpFlowShould` checks configured assertion methods and rejects method and algorithm mismatches. | Protect client credentials and select the authentication method and verification material for each registration. Independent confidential-client interoperability was not exercised. |
| Dynamic registration and management | `RegisterManagementAuthShould` checks bearer parsing and authenticated read; `RegisterReplaceFlowShould` exercises management updates. | Install the desired methods and supply admission and initial-token validation as applicable. No external registration client was exercised. |
| JAR and PAR | `ExternalRequestUriFlowShould` checks registered retrieval, malformed commitments and body limits; `ParDpopCompositionShould` checks PAR binding and redemption. | Configure algorithms, keys, registered URIs, and fetch policy. A PAR handle is not external request-object support. |
| Issuer metadata | `EndpointActivationShould` compares mapped routes and discovery fields; `IssuerPathDiscoveryShould` checks issuer-path metadata and JWKS. | Publish exact issuer URLs and usable signing keys. Metadata assertions are not proof of client acceptance. |
| Sender constraints and step-up | `BrowserProfileHostShould` checks a token nonce challenge; `ParDpopCompositionShould` checks a bound PAR proof. | Maintain key continuity and shared atomic replay state; supply resource authentication requirements and an authentication context provider for step-up. No browser-side DPoP proof was observed. |
| Sessions and logout | `LogoutHttpShould` checks session binding, missing or rejected Scheduling submission, and queued delivery using an in-repo receiver. | Implement the OP interaction and RP validation. Iframe, cookie, form submission and external RP receipt have not been verified. |
| Explicit historical choices | `HistoricalBrowserFlowShould` covers registered implicit, hybrid and `none` responses, validated redirect errors, and the response-mode safety opt-out. | Historical availability does not change RFC 9700 or RFC 10017. The password grant and each `Relax*` setting remain explicit choices. |
| CIBA | Deferred; no CIBA endpoint or interoperability evidence. | Device authorization and back-channel logout are different contracts. |

## Caveats

- Token cleanup needs `SchemataSchedulingFeature` and a registered token repository.
- DPoP proof replay markers and server-provided nonces use the conditional operations of
  `ICacheProvider`: proof markers under direct cache keys, server nonces through the cache-backed
  `nonce` token-store slot. Multi-instance deployments require a shared atomic backend, such as
  `RedisCacheBackend`.

## See also

- [OIDC Server cookbook](../cookbook/oidc-server.md) — seed a client and drive the code + PKCE flow
- [Identity](identity.md) — the user store the bridge reads
- [Authorization guide](../guides/authorization.md) for a confidential client and a protected resource
- [Transport surfaces](transport-surfaces.md#http-protocol-surfaces) for HTTP protocol ownership.
