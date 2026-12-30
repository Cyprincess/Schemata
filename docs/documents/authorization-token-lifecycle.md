# Authorization Token Lifecycle

This reference describes how the authorization server issues, renews and revokes credentials,
and how continuations inherit authentication and session authority.

## Where the code lives

| Concern | Source |
| --- | --- |
| Issuance and expiry | `src/Schemata.Authorization.Foundation/Services/AuthorizationSignInService.cs`, `src/Schemata.Authorization.Foundation/Services/TokenService.cs` |
| Redemption and refresh rotation | `src/Schemata.Authorization.Foundation/Handlers/AuthorizationCodeHandler.cs`, `src/Schemata.Authorization.Foundation/Handlers/RefreshTokenHandler.cs`, `src/Schemata.Security.Foundation/Stores/RepositoryTokenStore.cs` |
| Registration token management | `src/Schemata.Authorization.Foundation/Handlers/RegisterHandler.cs`, `src/Schemata.Security.Foundation/Stores/RepositoryTokenStore.cs` |
| Session authority and Native SSO | `src/Schemata.Authorization.Foundation/Services/DefaultOpSessionService.cs`, `src/Schemata.Authorization.Foundation/Handlers/NativeSsoTokenExchangeHandler.cs`, `src/Schemata.Authorization.Foundation/Advisors/AdviceRefreshTokenDeviceSecret.cs` |
| Grant profile and authentication event | `src/Schemata.Authorization.Foundation/Advisors/AdviceAuthorizeGrantProfile.cs`, `src/Schemata.Authorization.Foundation/Services/AuthorizationGrantContexts.cs`, `src/Schemata.Authorization.Foundation/Services/AuthorizationSignInService.cs` |

## Token timestamps and refresh bounds

Token-endpoint issuance captures `issuedAt` from the configured `TimeProvider` before key
resolution. The issuer passes the selected timestamps to JWT creation and stores the same expiry
on the corresponding `SchemataToken` row. The signer checks that the selected expiry is still in
the future. An authorization code has its own timestamp and lifetime.

The first refresh token stores its absolute chain deadline in the grant context. Each successor
uses the earlier of that deadline and `issuedAt + RefreshTokenLifetime`. Signing latency does not
extend either bound, and exchange checks the deadline before publishing credentials. This is an
absolute bound rather than a sliding or inactivity window.

## Refresh family fencing

Refresh grants carry a family identifier separate from authorization, session, device, and token
resource identities. The repository store uses `FamilyKey` with the family marker type to find
the marker; the marker’s `Family` and `Key` also carry the family identifier. Consumers supply
resource `Name` on the marker and ordinary token rows through the same naming policy. With
rotation enabled, the store commits predecessor redemption, successor rows, and the marker
version in one unit of work.

Revocation of a family-bound refresh token or reuse of a redeemed token by its bound client
invalidates the family marker and revokes its token rows. A rotation cannot publish successors
against an invalidated marker. Pruning retains family markers. Native SSO device secrets can share
the family and the same token batch. Consume the returned successor only; reuse can leave both
requests without usable credentials.

Family operations report success only when every dependent write lands. Marker creation and refresh,
predecessor redemption, member publication, and member revocation each require `MutationResult.Applied`;
a repository advisor that blocks or handles one of these writes fails the family operation with
`FAILED_PRECONDITION`, and the unit of work rolls back its staged rows, so a vetoed rotation publishes
no partial successor set. Prune and participant retirement remain sweeps and report only the rows they
actually removed.

`RepositoryTokenStore.TryRedeemAsync` admits a supplied `Valid` or `Authorized` token.
A supplied `Redeemed` or `Revoked` token returns `false` before a storage write. An admitted
transition commits through the repository's timestamp compare-and-swap.

## Access token validation and revocation

The default validator requires a current `Valid` access-token row. It validates the signed payload
kept for an opaque reference, or verifies the presented JWT/JWE and its access-token type, then
checks the resource audience. The opt-in `UseStatelessJwtValidation()` accepts signed access JWTs,
resolves the current client and validates the signature, claims and audience without reading a token
row. It does not observe the row's revocation or refresh-family invalidation. Short access-token
lifetimes limit that window. If a client is still present and its token otherwise validates, a row
update alone does not make the JWT unusable.

Code redemption precedes signing and token publication. Replay returns `invalid_grant` after
attempting dependent revocation for the code's linked family or authorization. Publication checks
the redeemed code again inside its transaction and revisits status after commit to cover a
concurrent replay. A token response alone does not establish that its credentials survived a
concurrent revocation. Storage failures propagate; begin a new authorization attempt when an
exchange may have consumed the code.

Sources: `src/Schemata.Authorization.Foundation/Authentication/{StatefulAccessTokenValidator,StatelessJwtAccessTokenValidator}.cs`,
`Handlers/AuthorizationCodeHandler.cs`, `Advisors/AdviceCodeExchangeValidation.cs` and
`Services/AuthorizationSignInService.cs`.

## Registration access token rotation

RFC 7592 management rotation is fenced through `ITokenStore<TToken>.TryRotateAsync`, not through
a refresh-family batch. The store redeems the predecessor and publishes the prepared successors
in one repository unit of work; a rotation that loses the concurrency check returns `false` and
publishes no successor. A repository advisor that blocks or handles the predecessor redemption or
a successor insert fails the rotation with `FAILED_PRECONDITION`, and the unit of work rolls back
so the predecessor stays unspent and no partial successor set lands. The framework never returns a
redeemed predecessor as usable: GET and PUT respond `401 invalid_token` once the row has moved.

`RotateRegistrationTokens` defaults to `false`; GET and PUT then return the current token. With
rotation enabled, retain the successor returned by each successful response. `RegistrationTokenLifetime`
defaults to `null` for no expiry. For a finite configured lifetime, each new token receives an expiry
calculated by the registration handler.

PUT commits replacement metadata, public key rows, and applicable client secret changes before
optional registration-token rotation. A failed rotation can return `401 invalid_token` after
the metadata update has committed. Atomic predecessor/successor replacement does not roll back
that earlier update.

Software statements ([RFC 7591 §2.3](https://www.rfc-editor.org/rfc/rfc7591.html#section-2.3))
use the host's `ISoftwareStatementValidator`. Return
`SoftwareStatementValidationResult.Invalid` for failed signature or validity checks,
`Unapproved` for a valid statement the server does not approve, or `Approved(claims)` for verified,
approved metadata. The first two map to `invalid_software_statement` and
`unapproved_software_statement`. Approved claims override the plain request before mapping and
advisors on both POST and PUT. Server-managed identifiers and credentials are excluded from that
overlay; malformed metadata types produce `invalid_client_metadata`. Without a host validator,
the server rejects statements as unapproved.

`UseDynamicClientRegistration()` installs create (POST) and read (GET). Supply
`IInitialAccessTokenValidator` for create; the default path rejects an unapproved request with
`401`. The management URI uses a different, bound registration access token. Install
`UseRegistrationReplace()` or `UseRegistrationDelete()` for PUT or DELETE at that URI. PUT replaces
writable metadata: an omitted field takes its profile default rather than retaining the old value.
Language-tagged fields retain their tags, and optional DPoP and RAR advisors own their metadata.

## Native SSO session authority

Native SSO records whether the grant uses online or offline session authority. An online grant has
a server-side OP-session authority slot with its own configured lifetime. The slot carries an
opaque generation minted at establishment, and the grant persists the generation it was born
under; Native exchange and Native refresh must prove that exact generation against a live slot.
Expiry replaces the slot with a fresh generation and browser sign-out removes it, so a later
authorization under the same subject and session identifier establishes a new generation and
grants born under an older one return `invalid_grant`. Remaining access or ID token rows do not
prove the online session is active.

An `offline_access` Native grant uses its refresh-family marker as the offline authority. Refresh
rotation preserves that marker; family invalidation, original offline refresh revocation, or expiry
makes Native exchange and related refresh use invalid. Browser logout clears online authority but
does not end a separate offline family. Browserless continuations use the authority persisted on the
grant and never acquire an ambient browser session identifier.

## Persisted authentication events

`AuthorizationSignInService` resolves the authentication event after session identity is final.
It inherits a persisted `AuthorizationGrantContext` for a continuation. If no context was carried
in, it uses `IAuthenticationContextProvider` when registered, otherwise the principal's claims.
The context records subject, subject category, scope, profile, grant source, session association
and optional `acr`, `amr` and `auth_time`. Renewal does not use the issuance clock as a substitute
for `auth_time`. ID-token issuance requires both the OIDC profile and an end-user subject;
a front-channel response must additionally request `id_token`.

The same context is serialized onto authorization-code, access-token, refresh-token, and Native
SSO device-secret rows. Claims advisors project that context onto access/ID token destinations;
they do not call the provider on a continuation. Introspection reads `acr` and `auth_time` from the
stored row context, so the persisted lineage remains authoritative even when a JWT claim view
would differ. `Claim.Properties` remains an in-process destination mechanism and is not persisted
as protocol context.

### Token and security resource identity

`SchemataToken.Key` holds a semantic slot identifier. The repository store's slot writes use
`(Parent, Provider, Key)` inside a serializable query-then-write transaction. Family publication,
rotation and invalidation stage each operation's mandatory writes in its transaction.
`Name` identifies the token resource without an added uniqueness check; `FindByNameAsync` queries
that resource name. Framework token indexes are ordinary. Cache-backed slot
results carry `Key` and do not acquire a resource `Name` or pass through a repository naming advisor.
Persisting a slot through the repository-backed store requires the consumer naming policy.
`SchemataTokenConflicts.IsConflict<TToken>` matches the derived token resource descriptor, including
redemption, rotation, family-invalidation, and device-polling conflict paths.

`SchemataSecurity.Key` holds a parent-scoped credential label, distinct from its resource `Name`.
The key separation does not introduce a credential-selection API or policy: `ISecurityStore`
continues to list by parent with optional kind, usage, and status filters. The repository store
orders those rows by descending creation time, then `Key`. Protocol consumers keep their existing
credential-kind and status selection rules. See [Security](security.md#stored-resource-identity).

The source paths are `src/Schemata.Security.Skeleton/Entities/SchemataToken.cs`,
`src/Schemata.Security.Skeleton/Entities/SchemataSecurity.cs`,
`src/Schemata.Security.Foundation/Stores/{RepositoryTokenStore,CacheTokenStore,SecurityStore}.cs`,
and `src/Schemata.Authorization.Foundation/Services/SecurityParents.cs`.

## Native SSO issuance

On code exchange, `AdviceCodeExchangeDeviceSecret` uses the effective grant after scope
narrowing, not the original code scope alone. The grant must remain OIDC, include `openid` and
`device_sso`, and have a session identifier; the client must allow `device_sso`. An OAuth-only
exchange rejects a supplied `device_secret`. A valid existing secret must match the client,
device, session and active family to be reused. When starting offline authority from a code,
removing `offline_access` causes `invalid_grant` before publishing a new secret if no matching
family is established. Removing `device_sso` omits Native SSO issuance.

`UseNativeSingleSignOn()` routes the ID-token/device-secret exchange through
`NativeSsoTokenExchangeHandler` and the shared `AuthorizationSignInService`. The issuer applies
the configured access-token format, claims advisors, destinations, and target-client subject
projection. Reference access tokens persist a signed payload for authentication and introspection.

The handler requires trusted device-secret provenance and live online-session or offline-family authority.
Target scopes must fit registration policy and a valid target consent record, unless the configured
`IConsentModelProvider` grants implicit consent. Registered source scopes are not consent evidence;
independent target authorization may grant additional scopes. Omitted scope uses the persisted source
grant, checked against the same target policy. OAuth-only descendants cannot regain OIDC eligibility.

During refresh, `AdviceRefreshTokenDeviceSecret` searches by session and checks the secret's
application, session, resolved device, status, and expiry. `TokenHandler` carries the selected
secret and session in sign-in properties so
the response issuer can return the secret together with an ID token containing `ds_hash` and `sid`.
Native token exchange follows the shared ID/refresh-token grant and scope rules; it does not
rotate or echo the device secret.

## OAuth and OpenID Connect grant profiles

The authorize pipeline selects a trusted profile after PAR and Request Object normalization and
after client scope authorization. An authorized `openid` scope selects OpenID Connect; other
authorized scopes select OAuth. The profile is stored with the grant context and inherited by
authorization-code, refresh, device, and Native SSO continuations.

OAuth grants retain authorization code, PKCE, state, access and refresh tokens, and any enabled
OAuth extensions. The Profile endpoint can also serve a valid OAuth token with end-user provenance.
Application grants, including `client_credentials`, cannot use Profile as an end-user identity source.

ID Tokens, `session_state`, relying-party logout participation, and Native SSO device secrets are
created only for an OpenID Connect grant. An OAuth authorization request that supplies `id_token`,
top-level `nonce`, `claims.id_token`, `id_token_hint`, or `device_sso` is rejected as an incompatible
profile request. DPoP nonces are independent proof values carried in DPoP protocol messages.

`session_state` follows the OpenID Connect Session Management contract with a salt-only
interaction carrier. The authorize advisor mints a random salt per request, overwrites the
server-side `AuthorizeRequest.SessionStateSalt` with it, and carries it through the interaction
payload into the sign-in properties, so a client-supplied value never survives. The initial
value binds SHA-256 over `client_id`, the redirect origin, the current OP user-agent state
cookie value, and the salt, and serves same-request error redirects. The successful callback
recomputes it after session issuance from the live OP user-agent state; a sign-in that rotated
that state publishes the post-login value, while only the salt ever crosses the interaction.

Scope narrowing creates a descendant grant with its own ceiling. Dropping `openid` converts that
descendant to OAuth, and a later refresh cannot restore either the scope or OpenID Connect profile.
The separately issued parent credential remains unchanged. Discovery continues to describe the
features installed on the server rather than one grant's profile.

Sources for callback state: `src/Schemata.Authorization.Foundation/Advisors/AdviceAuthorizeSessionState.cs`
and `src/Schemata.Authorization.Foundation/Services/SessionStateFormulator.cs`.

## See also

- [Authorization protocol matrix](authorization.md#protocol-requirement-matrix) for feature
  activation and transport requirements.
- [Security resource identity](security.md#stored-resource-identity) for stored credential rows.
- [OIDC server recipe](../cookbook/oidc-server.md) for a public client's integration.
