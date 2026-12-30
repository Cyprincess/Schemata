# SCIM surface matrix

The paths below are relative to `ScimServiceProviderOptions.BasePath`, which defaults to `/scim/v2`. See [SCIM provisioning](scim.md) for registration, policy activation and the differences between Identity and Application ownership. SCIM JSON responses use `application/scim+json`.

## Where the code lives

- `src/Schemata.Scim/Controllers/ScimResourceController.cs` defines collection and instance routes.
- `src/Schemata.Scim/Controllers/ScimDiscoveryController.cs` defines discovery routes.
- `src/Schemata.Scim/Middleware/ScimErrorMiddleware.cs` handles protocol errors and body limits.

## Resource routes

| Collection | Installed by | Writable representation |
| --- | --- | --- |
| `/Users` | Identity `UseScim()` | Required `userName`, optional `displayName`, `active` and `externalId`. `groups` is read-only. |
| `/Groups` | Identity `UseScim()` | Required `displayName`, optional `members` and `externalId`. Membership is limited to direct Users. |
| `/Applications` | Authorization `UseScim()` | Public registration metadata, optional `externalId` and the ApplicationAuthorization extension. `clientId` is read-only. |

Every installed collection supports these paths:

| HTTP request | Successful response | Request or failure boundary |
| --- | --- | --- |
| `POST <collection>` | `201` with the representation, `Location` and `Content-Location` | JSON resource body. Duplicate normalized username or a conflicting domain binding can return `409 uniqueness`. |
| `GET <collection>` | `200 ListResponse` | Query string pagination, filter and projection. |
| `POST <collection>/.search` | `200 ListResponse` | SearchRequest body with the same query parameters. This is a read, not a write-policy operation. |
| `GET <collection>/{id}` | `200` with the representation and `Content-Location` | Optional projection. A missing or hidden target returns `404`. |
| `PUT <collection>/{id}` | `200` with the representation and `Content-Location` | JSON resource body. A missing target returns `404`; PUT does not create it. |
| `PATCH <collection>/{id}` | `200` with the representation and `Content-Location` | PatchOp body. A missing target returns `404`. |
| `DELETE <collection>/{id}` | `204` with no body | A missing target returns `404`. |

The built-in adapters use the entity `Uid` as the GUID string `id`. The shared controller sets `meta.location` when returning the full `meta` attribute and sets `Content-Location` on single-resource responses even when projection omits `meta`. URLs are built from the request's scheme, host and path base and the configured SCIM root. When behind a proxy, configure the host so these values represent the public URL. The optional authentication gate returns `401` for an unauthenticated caller; the optional write gate and domain ownership checks can return `403`.

`ListResponse` contains `schemas`, `totalResults`, `startIndex`, `itemsPerPage` and `Resources`. `startIndex` is one-based and values below one become one. A start past the end returns an empty `Resources` array. `count` defaults to `DefaultPageSize`, is capped at `MaxPageSize`, and is floored at zero; a zero count still reports `totalResults`. A nonempty `sortBy` returns `501`. Unknown collection query parameters are ignored.

## Discovery and unsupported paths

| HTTP request | Result |
| --- | --- |
| `GET /ServiceProviderConfig` | `200` with feature flags; `patch` and `filter` describe resource support and are true, while `bulk`, `sort`, `changePassword` and `etag` are false. |
| `GET /ResourceTypes` | `200 ListResponse` containing the registered types. |
| `GET /ResourceTypes/{id}` | `200 ResourceType` for a registered ID or name, otherwise `404`. |
| `GET /Schemas` | `200 ListResponse` with the discovery schemas and installed resource schemas. |
| `GET /Schemas/{id}` | `200 Schema` for an exact registered identifier, otherwise `404`. The catch-all route accepts HTTPS schema identifiers with path separators, including their percent-encoded form. Clients can follow the schema's `meta.location` from the list. |
| `POST`, `PUT`, `PATCH`, `DELETE` on the discovery paths | `405`. |
| `POST /Bulk` or `POST /.search` | `501`. |
| `GET`, `POST`, `PUT`, `PATCH`, `DELETE /Me` | `501`. |
| `GET` at the SCIM root, or requests to unregistered collection paths | Ordinarily `404` under the SCIM middleware. |

All five discovery GETs return a SCIM `403` error if the `filter` query parameter is present, including when it is empty or repeated. They ignore other query parameters, including pagination, sorting and attribute projection. The collection responses remain complete and retain their order. The SCIM resource authentication gate does not apply to these routes.

The SCIM middleware converts unstarted `404`, `405` and `415` responses under the configured root to the SCIM error format. It also converts protocol exceptions before the response starts. It does not rewrite responses already sent by the host.

## SCIM errors

The envelope contains the Error schema URI, string `status`, optional `scimType` and optional `detail`.

| Status | `scimType` | Typical condition |
| --- | --- | --- |
| `400` | `invalidSyntax` | Invalid JSON, missing SearchRequest or PatchOp schema, or unsupported PATCH operation verb. |
| `400` | `invalidFilter` | Invalid filter grammar, attribute, value type or complexity, or a User `userName` literal rejected by the selected normalization rules. |
| `400` | `invalidPath` | Invalid PATCH attribute path. |
| `400` | `invalidValue` | Invalid attributes or projections, User password input, an empty or oversized PATCH operation list, or Application metadata rejected by the [Authorization policy](authorization.md#managers). |
| `400` | `noTarget` | Missing path for `remove` or unmatched filtered `add` or `replace`. |
| `400` | `mutability` | A read-only or immutable change, or removal of a required attribute. |
| `401`, `403`, `404`, `405`, `501` | omitted | Authentication, permission, missing target or route, unsupported method, or unimplemented operation. |
| `409` | `uniqueness` | Username, role name or domain binding conflicts reported as uniqueness failures. |
| `413` | omitted | Request body limit exceeded. |
| `415` | `invalidSyntax` | Unsupported request media type. |
| `500` | omitted | Unexpected failure; unhandled non-Schemata exceptions receive generic detail. |

## Standards boundaries

The matrix classifies this profile against [RFC 7643](https://www.rfc-editor.org/rfc/rfc7643) and [RFC 7644](https://www.rfc-editor.org/rfc/rfc7644), not against a particular client's provisioning profile. For every row, gRPC is **Not applicable**: SCIM is an HTTP protocol and Schemata provides no SCIM gRPC API. AIP Resource naming, soft-delete and error contracts are likewise **Not applicable** to this surface; SCIM uses its own wire identifiers, lifecycle and error schema.

| Requirement or capability | HTTP | Implementation boundary |
| --- | --- | --- |
| Resource IDs and metadata (RFC 7643 §3.1; RFC 7644 §3.3) | Partial | Server-assigned UIDs are stable across rename; read-only fields are discarded on create/PUT. Projection may omit `meta.location` even on create, while the `Location` header remains present. |
| Provisioning-domain `externalId` (RFC 7643 §3.1) | Enforced | Binding lookup is scoped by domain and resource type. Schemata additionally rejects duplicates in that scope. |
| User attributes and Group membership (RFC 7643 §§4.1–4.2) | Partial | Required username and Group display name are checked. The adapter exposes a minimal User and direct User membership only; password provisioning and the Enterprise User extension are not installed. |
| Custom Application resource (RFC 7643 §§3.2–3.3) | Enforced | Project-defined resource and authorization extension are declared in discovery. They are not SCIM core schemas or dynamic client registration routes. |
| Caller-to-policy mapping and HTTP challenges (RFC 7644 §2) | Partial | Opt-in gates check authentication and writes. On authentication failure the controller challenges the selected or default scheme when available and supplies a SCIM `401` if the response has not started. Configure the scheme to supply `WWW-Authenticate`. |
| Credential validation, read policy and deployment TLS (RFC 7644 §§2, 7.2) | Application responsibility | Configure authentication, read policy, provisioning-domain resolution and HTTPS in the host. |
| Collection queries (RFC 7644 §§3.4.2–3.4.3) | Enforced | Registered collections accept list and `.search`, including index pagination and schema-bound filters. Sorting is optional and not supported. |
| Cross-resource query (RFC 7644 §§3.4.2.1, 3.4.3) | Not implemented | Root GET has no list route; root POST `.search` returns `501`. |
| Write schemas and mutation rules (RFC 7643 §3; RFC 7644 §§3.5.1–3.5.2) | Partial | Create and PUT require the primary resource schema and required extension URIs in `schemas`. PATCH validates its schema and operation list, and uses one domain write. `active` on User is defaulted by the domain mapper if removed; see [query and write configuration](scim.md#query-and-write-configuration). |
| Delete (RFC 7644 §3.6) | Enforced | Successful removal returns `204` and the removed resource disappears from reads; a suppressed or vetoed primary mutation fails instead of returning `204`. |
| SCIM JSON error envelope (RFC 7644 §3.12) | Enforced | SCIM-generated protocol errors carry the HTTP status as a JSON string, with the SCIM error schema and a keyword where supplied. |
| Discovery read query controls ([RFC 7644 §4](https://www.rfc-editor.org/rfc/rfc7644.html#section-4)) | Enforced | All five discovery GETs implement the section's `SHOULD` to return `403` for a supplied `filter` and its `SHALL` to ignore other query controls. |
| PRECIS username comparison (RFC 7644 §5) | Partial | Uses the newer UsernameCaseMapped implementation with the [Identity normalization boundaries](identity.md#username-normalization). |
| Bulk, `/Me`, and resource versioning (RFC 7644 §§3.7, 3.11, 3.14) | Not implemented | Bulk and `/Me` return `501`. There is no SCIM ETag, `meta.version` or conditional-write contract. |
| Cursor pagination ([RFC 9865](https://www.rfc-editor.org/rfc/rfc9865) §§2–4) | Not implemented | A supplied `cursor` has no effect. Use `startIndex`; the response carries no cursor. |
| SCIM events ([RFC 9967](https://www.rfc-editor.org/rfc/rfc9967) §2) | Not implemented | The protocol registers no SCIM event routes or event schema. |

## See also

- [SCIM provisioning](scim.md) covers the domain bindings, provider setup and provisioning scenarios.
- [Transport surfaces](transport-surfaces.md) distinguishes SCIM from account, registration and resource APIs.
