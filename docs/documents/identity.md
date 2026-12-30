# Identity

`Schemata.Identity.Foundation` registers ASP.NET Core Identity services and the Schemata `AuthenticateController<TUser>` for HTTP sign-in and account operations. `Schemata.Identity.Skeleton` supplies the entities, managers, stores and mutation owners. Use the managers for in-process administration and the [SCIM Identity adapter](scim.md#identity-users-and-groups) for external provisioning. Identity supplies neither native User/Role management routes nor an account gRPC service.

## Where the code lives

| Responsibility | Source |
| --- | --- |
| Service and capability registration | `src/Schemata.Identity.Foundation/Extensions/ServiceCollectionExtensions.cs`, `src/Schemata.Identity.Foundation/Extensions/IdentityCapabilityExtensions.cs` |
| Controller route activation | `src/Schemata.Identity.Foundation/Runtime/IdentityControllerConvention.cs`, `src/Schemata.Identity.Foundation/Controllers/AuthenticateController.cs` and its partial files |
| Credential verification and issuance | `src/Schemata.Identity.Foundation/SchemataSignInManager.cs`, `src/Schemata.Identity.Foundation/Handlers/IdentityOperationHandler.Sign.cs` |
| User persistence and deletion | `src/Schemata.Identity.Skeleton/Managers/SchemataUserManager.cs`, `src/Schemata.Identity.Skeleton/Stores/SchemataUserStore.cs`, `src/Schemata.Identity.Skeleton/Mutations/UserResourceMutation.cs` |
| Username profile and table inputs | `src/Schemata.Identity.Skeleton/Services/UsernameCaseMappedNormalizer.cs`, `eng/precis.generate.cs` |

## Feature registration

`UseIdentity()` activates the HTTP and authentication dependencies, the default `SchemataUser` and `SchemataRole` types and their stores. It installs login, refresh, sign-out, continuation and profile actions. The generic overloads select custom User and Role entities, optionally with all five auxiliary entity types or with custom stores over the built-in auxiliary types. User and Role types derive from the corresponding Schemata entity and have a parameterless constructor. Custom stores implement `IUserStore<TUser>` and `IRoleStore<TRole>` and need the transactional provisioning capabilities for the Schemata manager paths that use them.

| Optional delegate | Configuration |
| --- | --- |
| `identify` | `SchemataIdentityOptions`, including the login challenge URI. |
| `configure` | ASP.NET Core `IdentityOptions`, including password, lockout and sign-in policy. |
| `build` | The configured `IdentityBuilder`, for custom validators, token providers and related services. |
| `bearer` | Queues the default-name `BearerTokenOptions`. This does not configure the named Identity bearer scheme; configure access and refresh lifetimes through named options for the scheme actually used. |

Register a repository for every selected entity type. The feature registers the closed stores and mutation owners, not those repositories. When a custom store persists different relationships, provide corresponding `IResourceMutation<TUser>` or `IResourceMutation<TRole>` implementations for the deletion lifecycle rather than relying on the built-in relationship layout.

## HTTP account operations

The default controller and handlers use JSON for request and response bodies. `UseIdentity()` activates authentication and authorization. Authentication establishes the caller's principal; authorization enforces the actions marked `[Authorize]` in the **Caller** column and any applicable host policy. Use `schema.UseAuthentication(...)` to configure the host's schemes or policy.

MVC includes an optional action when its request handler is registered for the selected User type. The **Default registration** column lists the capability methods that install those handlers. An application can also register its own handler for the same closed request and response types.

| Method and path | Default registration | Caller | Behavior |
| --- | --- | --- | --- |
| `POST /Authenticate/Login` | Base | No action-level requirement | Verifies the selected login key and credentials and issues bearer tokens on success. |
| `POST /Authenticate/Refresh` | Base | No action-level requirement | Accepts a refresh token in the request body and issues replacement bearer tokens on successful renewal. |
| `POST /Authenticate/SignOut` | Base | Authenticated | Runs sign-out observers and invokes sign-out for the application and bearer schemes. |
| `GET /Authenticate/Continue` | Base | No action-level requirement | Resolves a protected continuation to a local redirect target. |
| `GET /Account/Profile` | Base | Authenticated | Resolves the account and returns the caller's profile claims. |
| `POST /Authenticate/Register` | `UseRegistration()` | No action-level requirement | Creates an account; issues credentials if the operation returns a successful sign-in principal. |
| `GET /Authenticate/Confirm` | `UseAccountConfirmation()`, `UseEmailChange()` or `UsePhoneNumberChange()` | No action-level requirement | Confirms a current contact for an anonymous caller or applies a contact change to the authenticated account. |
| `POST /Authenticate/Code` | `UseAccountConfirmation()` | No action-level requirement | Requests an account confirmation code. |
| `POST /Authenticate/Forgot`, `POST /Authenticate/Reset` | `UsePasswordReset()` | No action-level requirement | Requests a password reset code or submits it with a new password. |
| `PUT /Account/Profile/Password` | `UsePasswordChange()` | Authenticated | Changes the caller's password. |
| `PUT /Account/Profile/Email` | `UseEmailChange()` | Authenticated | Starts an email change by sending a code. |
| `PUT /Account/Profile/Phone` | `UsePhoneNumberChange()` | Authenticated | Starts a phone change by sending a code. |
| `GET`, `POST`, `PATCH /Authenticate/Authenticator` | `UseTwoFactorAuthentication()` | Authenticated | Retrieves authenticator setup/state, enables the factor, or disables it, respectively. GET can generate a key and recovery codes for an account that has not enabled the factor. |

Account actions dispatch commands or queries; sign-out and continuation operate on the HTTP context directly. See [extension points](#extension-points) for request advisors and channel senders.

### Registration confirmation

When sign-in policy requires confirmation, registration sends codes to the required, unconfirmed contacts. Delivery uses the email address and complete phone number set by registration advisors before the manager derives the stored comparison values. If policy requires both contacts and neither is confirmed, registration sends a separate code to each.

Submit `EmailAddress` or `PhoneNumber` with `code` as query parameters to `GET /Authenticate/Confirm`. An anonymous request resolves the account by its current contact and confirms that contact without changing its stored address or invalidating the other contact's code. A signed-in request uses the caller's own account to redeem a contact-change code. The HTTP `204` response does not by itself establish that a code was accepted; a missing account and an invalid code also yield that response.

### Credential issuance and renewal

`SchemataSignInManager<TUser>` resolves the selected alias, calls `CheckPasswordSignInAsync` with lockout-on-failure, then checks whether another factor is needed. An unremembered account with two-factor enabled must supply a valid authenticator or recovery code. Without a code, the handler challenges instead of issuing credentials. If a remembered-device ticket satisfies the check, a supplied code is not verified and the authentication evidence remains password-only. Login advisors and then host sign-in observers run before final issuance. A later refusal prevents issuance but does not undo earlier effects such as recovery-code redemption.

Login and registration return a `SignInDecision` with the effective cookie preference after execution. `use_cookies: true` requests an application cookie in addition to the bearer response; it does not request persistence or a remembered-device grant. An advisor can change that preference on the execution side. The originating HTTP host invokes its sign-in observers once and issues the application cookie, when selected, and the bearer response.

A challenge issues neither credential and can record a pending two-factor user for login. A policy denial after completed second-factor verification clears the temporary external and pending-factor cookies before the originating HTTP host sends the error response. Applications can handle the error with an exception filter; the default renderer includes public details and retry guidance. These outcomes apply to both in-process dispatch and RabbitMQ.

Refresh unprotects the ticket and rejects missing or elapsed expiry, an invalid security stamp or an administratively inactive user. It rebuilds the principal and carries forward authentication-event claims, rather than treating renewal as a fresh login. Host renewal observers can preserve or validate session lineage. This account API's bearer credentials are separate from the OAuth/OIDC tokens issued by [Authorization](authorization.md).

Sign-out invokes both schemes after host observers complete. Only one observer may provide the response. In the built-in ASP.NET Core bearer scheme, sign-out does not revoke an already issued opaque bearer ticket. Do not infer token revocation from the endpoint's success status.

### Sign-in redirect

The application cookie scheme's login-redirect event returns `401` when `LoginUri` is unset. When set, the event redirects to that URI with a `continue` query parameter containing the original `PathBase + Path + QueryString` protected by ASP.NET Core Data Protection. This behavior applies to that event, not every unauthenticated request. The host owns the sign-in UI, if any.

`GET /Authenticate/Continue?continue=<value>` unprotects the value and redirects only to a local URL. Invalid or nonlocal values produce validation errors. The endpoint does not authenticate the caller, consume the value once, or replay the original HTTP request. Authorization's interaction URI is configured separately.

## Entity identity and deletion

`SchemataUser` and `SchemataRole` have a GUID primary key `Uid`. The inherited `Id` is an unmapped alias of `Uid`; `ConcurrencyStamp` is also unmapped and projects the `Timestamp` concurrency token. The app supplies a short `Name` in a repository add advisor; the repository derives `users/{user}` or `roles/{role}`. These canonical names are independent of username, display name and `Uid`.

`FindByIdAsync` accepts the persistence GUID. `GetUserAsync` resolves the principal's canonical subject through `FindByCanonicalNameAsync`, including when the last canonical-name segment resembles a GUID. User claims, logins, tokens and role links store canonical `users/{name}` references; role claims and links store canonical `roles/{name}` references. Use a regular EF Core `DbContext` with the Schemata mappings for these separate key shapes.

The built-in `IResourceMutation<TUser>` and `IResourceMutation<TRole>` implementations stage entity removal and dependent cleanup together. User deletion removes associated user claims, logins, user tokens and role links. Role deletion removes role claims and role links. A blocked dependent removal fails the mutation rather than leaving the deleted identity's built-in relationships behind. If the primary removal returns `NoWrite`, the built-in store returns an Identity failure and skips cleanup. Direct repository writes bypass these lifecycle owners. The built-in entity types do not implement soft delete.

### Subject reuse in an OIDC deployment

The Identity principal factory puts the canonical user name in `sub`. When the authorization server emits a public OpenID Connect ID-token subject from that principal, the wire value inherits the same name. [OpenID Connect Core §§5.7 and 8](https://openid.net/specs/openid-connect-core-1_0.html#ClaimStability) requires `sub` never to be reassigned within an issuer. **Application responsibility (OIDC HTTP):** reserve canonical names for past subjects, or otherwise arrange a non-reassignable subject policy, if distinct users can replace deleted accounts. Identity does not tombstone names. Pairwise projection uses the canonical subject as an input and does not make name reuse safe. **Not applicable (gRPC):** Identity has no OIDC token gRPC surface.

### Administrative state and existing credentials

`AdministrativelyActive` defaults to `true`. `SetAdministrativeActiveAsync` persists a change and rotates the security stamp on a store that supports stamps. Activation and deactivation leave temporary lockout (`LockoutEnd`) unchanged. The default password login and bearer refresh paths check the flag before issuing credentials. SCIM User `active` maps to this state.

Existing credentials have different lifetimes. The built-in application cookie checks the rotated stamp on its configured validation cadence. The built-in bearer handler admits a previously issued access ticket based on its protection and expiry, not this flag on each request. Applications requiring immediate invalidation must add a suitable session or request-time check; changing the administrative flag alone is not synchronous revocation.

## Username normalization

`UsernameCaseMappedNormalizer` is the default `ILookupNormalizer`. It preserves the input in `UserName` and produces the comparison key for `NormalizedUserName`. Call the manager's `NormalizeName` for the key; call `FindByNameAsync` with raw input. The default lookup treats invalid normalization input as no match.

The manager's `NormalizeNameFragment` uses `IUserNameComparison` when the selected `ILookupNormalizer` implements it. Implement both interfaces on the same replacement normalizer to distinguish fragments from complete usernames. Fragment keys must be comparable to the full username's normalized key. The default fragment preparation maps width, case and NFC without enforcing the full username profile. If the selected normalizer has no fragment capability, the manager uses its ordinary username normalization.

The default normalizer validates UTF-16, maps width, lowercases, applies runtime NFC, and validates PRECIS IdentifierClass, contextual characters and the Bidi Rule per userpart. Its mapping and property tables use IANA and Unicode 6.3 data. It repeats normalization up to four passes to obtain a stable key. The implementation requires exactly one ASCII space between parts and rejects leading or trailing spaces. [RFC 8265 §3.1](https://www.rfc-editor.org/rfc/rfc8265#section-3.1) permits one or more separators between userparts, so this acceptance profile is stricter. [RFC 8265 §3.3](https://www.rfc-editor.org/rfc/rfc8265#section-3.3), [RFC 8264 §7](https://www.rfc-editor.org/rfc/rfc8264#section-7) and [RFC 5893 §2](https://www.rfc-editor.org/rfc/rfc5893#section-2) describe case-mapped enforcement, repeated preparation and the Bidi Rule. Username profile coverage is **Partial** on Identity and SCIM HTTP and **Not applicable** on gRPC here. The database provider's comparison and collation also affect key lookups; the normalizer alone does not set a database collation.

The manager uses separate `IEmailNormalizer` and `IPhoneNumberNormalizer` services. By default, the email comparison key is uppercased, and a complete phone input starts with `+` and a nonzero digit and contains at most 15 digits. The default phone normalizer removes the plus sign for storage and lookup. An update preserves an unchanged stored phone value, normalizes a new value, or clears the phone when set to `null`.

## Alias selection and write ownership

`UseUserNameAliases(UserNameAliasMode mode)` selects how registration and login choose a key:

| Mode | Key selection |
| --- | --- |
| `Disabled` (default) | Requires `username`. Registration accepts contact email and phone; login rejects alternate key fields. |
| `Enabled` | Prefers a supplied `username`. Otherwise requires exactly one contact key, `email_address` or `phone_number`. |
| `Explicit` | Uses `username_type`: `user-name`, `email` or `phone-number`. The selected field is required; other contact fields may coexist. |

Registration assigns the selected key to `UserName`; for a phone alias it uses the canonical digits. Registration and login accept a complete phone number or a `phone_region` calling code plus a national `phone_number`. Supplying both a leading-plus number and a region is invalid. `username_type` is rejected outside Explicit mode. Request validation uses `IValidationAdvisor<TRequest>` with `Operations.Create` on registration and `Operations.Authenticate` on login before alias selection. Under the default stores zero or multiple lookup matches fail login in the same way, and any selected key still goes through credential and account admission checks.

For user creates and updates, the manager runs its user validators, normalizes `UserName`, `Email` and `PhoneNumber`, then runs `IIdentityAliasUniquenessAdvisor<TUser>` before staging. The built-in advisor checks the final comparison keys in the caller's transaction and excludes the user's own UID on update. Invalid contact phone input at normalization produces the `INVALID_PHONE_NUMBER` violation on `phone_number`. Domains can customize key selection, normalization and alias uniqueness through DI.

The transactional manager overloads stage through `IUserProvisioningStore<TUser>` or `IRoleProvisioningStore<TRole>`. Passing an outer `IUnitOfWork` leaves staging exceptions, commit and rollback to its caller. Otherwise the built-in stores open a serializable transaction. The manager or store that owns it reports `ConcurrencyFailure` when a conditional write rejects a stale version and rollback is confirmed. The conflict can surface while staging on LinqToDB or during commit on EF Core. Uniqueness failures, cancellation, unknown commit outcomes and post-commit failures keep their existing error categories.

Recovery-code redemption returns `false` for a confirmed concurrent loss. An unconfirmed save outcome propagates as an exception; the attempted redemption may already have consumed the code.

## Extension points

Request advisors receive the request and `IdentityOperationExecution<TResponse>` carrying the operation and principal. A handled advisor supplies the response on that execution object. Operation-specific advisor stages can inspect or customize registration, login, renewal, profile, recovery and two-factor handling.

Email and SMS paths resolve an application `IMailSender<TUser>` or `IMessageSender<TUser>` when the channel is needed. Activating a capability does not configure delivery; the operation fails at that point if the sender is missing.

## See also

- [Identity guide](../guides/identity.md) walks through registration, login and refresh.
- [SCIM provisioning](scim.md#identity-users-and-groups) covers directory-managed users and groups.
- [Authorization](authorization.md) covers OAuth and OpenID Connect tokens.
