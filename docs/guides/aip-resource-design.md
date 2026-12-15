# Design a resource API with AIPs

Use the API Improvement Proposals (AIPs) to design a named resource, choose its operations, and check what clients receive over HTTP and gRPC. Start with the working Student API from [Getting Started](getting-started.md); the guide uses that experience as a baseline rather than extending the sample.

## Choose resources and parents

List the nouns clients must create, address, and manage independently. Keep internal persistence concepts behind the API. Choose parents for ownership and lifetime, then use references for relationships that cross that hierarchy. [AIP-121](https://google.aip.dev/121) covers resource design, including acyclic containment and client-supplied associations.

Declare one addressable `[CanonicalName]` pattern on each resource entity and register the entity explicitly with `Use<...>()` or `AddResource<T>()`. The pattern drives routes, service names, and parent scoping. Supply the leaf `Name` on the server; clients address rows by the derived canonical `name`. Use canonical-name strings for independent references and add type or existence checks where your application requires them. See [Resource naming](../documents/resource/resource-naming.md).

## Choose the public shapes

Define a persistence entity, a Create/Update request, a single-resource detail, and a List item. Decide which fields the client can set and which are server-owned, sensitive, immutable, or presence-sensitive. Map input and output deliberately. Make the resource schema consistent wherever the API claims to expose the same resource; unrelated write DTOs or static list summaries are not client-selected [AIP-157](https://google.aip.dev/157) partial responses.

Use [AIP resource modeling](../documents/resource/aip-modeling.md#requirement-matrix) to check identity, field behaviors, names, and value formats. A string state or an expiration timestamp carries data; it does not implement a transition or expiration policy.

## Choose standard methods and actions

Enable Get and List for an ordinary resource. Use Create to add, Update to change client-settable fields, and Delete to remove. Use a custom method for a distinct business action, such as `publish`, and select instance or collection scope. [AIP-136](https://google.aip.dev/136) requires POST when a method mutates data or has a side effect. Keep the choice of HTTP binding and RPC contract explicit; see [AIP interactions](../documents/resource/aip-interactions.md#method-selection).

Put a reusable persistence invariant in a repository advisor. Use dispatcher policy for authorization that can run before the handler, and handler advisors for row filtering or instance checks. Keep each state transition and mutation in one handler. Use Scheduling to run work later or durably in the background; use Flow when the process itself has durable steps and waits. Schemata's execution projection differs from the [AIP-151](https://google.aip.dev/151) Operation and shared Operations service; compare the [business logic matrix](../documents/resource/aip-business-logic.md#requirement-matrix) before advertising an LRO contract.

## Activate access policy

Register default providers with `UseSecurity()`. Use `WithAuthentication(scheme)` on the Resource builder to activate authentication for an installed scheme, and `WithAuthorization()` to activate coarse permissions, access providers, and entitlement advisors. Implement the policies for the operations you expose. A permission denial concerns the attempted operation, not the Get permission for the same target. Use the missing-target hook for a parent-aware disclosure policy where needed. See [Security](../documents/security.md) and the [AIP-211 assessment](../documents/resource/aip-business-logic.md#requirement-matrix).

## Verify

Exercise each enabled transport independently:

1. Send a valid request and record the route or RPC, its target, and its actual response fields.
2. Check that mapping preserves permitted input and ignores server-owned fields as intended. Confirm the correct parent and canonical name after creating, reading, and updating a child.
3. Compare an authorized lookup miss with a denied operation. Capture errors from transport binding separately from errors raised after dispatch.
4. Exercise the resource's concurrency and retries when clients use an ETag or request ID.
5. Inspect gRPC reflection and HTTP JSON, including collection names, enum and null representations, and error details. Publish only the behaviors you confirmed; generic custom methods do not supply specialized batch or revision semantics.

## Next steps

- [Add a resource](../cookbook/adding-a-resource.md) with separate HTTP and gRPC DTO roles.
- [Publish a resource with a business action](../cookbook/resource-business-action.md).
- [Add access control](access-control.md) to the Student API.

## See also

- [Resource overview](../documents/resource/overview.md)
- [AIP modeling](../documents/resource/aip-modeling.md)
- [AIP interactions](../documents/resource/aip-interactions.md)
- [AIP business logic](../documents/resource/aip-business-logic.md)
