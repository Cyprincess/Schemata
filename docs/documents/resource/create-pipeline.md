# Create Pipeline

Create dispatches `CreateResourceRequest<TEntity,TRequest,TDetail>` and returns `CreateResultBase<TDetail>` internally. The [HTTP](http-transport.md) and [gRPC](grpc-transport.md) adapters unwrap the detail.

## Where the code lives

- Create and validate-only: `src/Schemata.Resource.Foundation/ResourceOperationHandler.Create.cs`, `src/Schemata.Resource.Foundation/ResourceOperationHandler.cs`.
- Request shaping and replay: `src/Schemata.Resource.Foundation/Advisors/ResourceCreateSanitizePipelineAdvisor.cs`, `src/Schemata.Resource.Foundation/Advisors/ResourceIdempotencyPipelineAdvisor.cs`.
- Repository mutation owner: `src/Schemata.Entity.Repository/ResourceMutation.cs`.

## Request and handler stages

1. Authentication and coarse authorization run first when activated. The sanitize wrap clears server-managed names, timestamps, `etag`, `uid`, owner and state fields from the request. A child Create over HTTP receives its structural parent from route values before dispatch.
2. The Create validation wrap calls `ValidationHelper` for request validation. `WithoutCreateValidation()` excludes this wrap, not the handler's validate-only branch. The idempotency wrap runs after validation when installed.
3. The request-container stage runs before mapping. The handler maps `TRequest` into `TEntity`, applies the requested parent to structural fields, then runs entity advisors. Instance access sees the mapped entity. Create has no target-row query for entitlements to filter.
4. For a live request, the handler opens a unit of work and calls `IResourceMutation<TEntity>.CreateAsync` with it. The default owner joins a repository to the transaction and stages an add; an application add advisor supplies the resource's leaf `Name`, and repository advisors derive `CanonicalName` and check repository-key uniqueness. The handler maps the detail before commit. Save preparation copies any updated concurrency stamp to a detail implementing `IConcurrency`.
5. `MutationResult.NoWrite` returns an empty result. An advisor returning `Handle` can also supply its own result through `HandledResponse`; this is distinct from a repository staging outcome. The response wrap derives the output parent and applies the configured detail tag before the idempotency wrap settles.

`IValidation.ValidateOnly` calls the selected mutation owner's `ValidateAsync` with `Operations.Create`. The default owner runs the installed repository add advisors, including application naming and canonical-name derivation when registered. A continuing outcome maps the candidate to the registered detail, without the prospective UID, concurrency stamp, timestamps or ETag. The preview can report a candidate name; it does not reserve it. A non-continuing owner check supplies no detail. This path does not stage, open a write transaction or publish commit callbacks. See [validation](../validation.md#resource-pipeline-integration) for the responsibilities of replacement owners and advisors.

## Idempotency

The installed idempotency wrap validates a nonempty `IRequestIdentification.RequestId` on Create, Update and eligible custom methods. It uses the effective scope's `ICacheProvider`. Within that cache namespace, the key partitions by entity type, operation, caller, target and ID. Create reads the request name after sanitization, so its target is normally empty; parent and other inputs still participate in the payload hash. Update uses the addressed name. An instance custom method uses the envelope's name; a collection method uses its parent.

The wrap hashes the serialized request DTO after outer sanitization and validation, not the raw HTTP or protobuf payload. A changed hash for a retained pending or finalized entry returns a `request_id` violation with `REQUEST_ID_PAYLOAD_MISMATCH`. For a live request, a matching finalized entry replays its shaped result after the applicable current target-access checks succeed. An identical pending request waits up to `IdempotencyPendingWait` (5 seconds by default), then fails with `ABORTED` if it cannot reserve or replay.

An identified Create or Update preview validates the caller and compares any retained fingerprint as if `validate_only` were false. The preview reads the entry without reserving, waiting for, or replaying it, then continues through the current permission and validation stages if there is no conflict.

Create and Update record completion through the unit of work. Requests that never reach mutation, report no write, or roll back with confirmation release their reservation. A committed response with an extractable detail replaces the reservation. Unknown outcomes, failure after commit, and commits without a replayable detail can leave a pending entry until expiration. The retention window is `IdempotencyRetention` (24 hours by default); this is cache-based deduplication, not permanent or transactional exactly-once delivery. Identified operations accept up to 36 printable ASCII characters. Hyphenated UUIDs compare in canonical form and opaque IDs are case-sensitive. Deployments sharing one replay scope must use the same cache. See [custom method settlement](custom-methods.md#dispatch-path) for handlers that own their own commits.

## Extension points

- Add a closed `IRequestPipelineAdvisor<CreateResourceRequest<TEntity,TRequest,TDetail>,CreateResultBase<TDetail>>` for request-wide policy.
- Add `IResourceCreateRequestAdvisor<TEntity,TRequest,TDetail>` for pre-mapping policy or `IResourceCreateAdvisor<TEntity,TRequest,TDetail>` for policy that needs the mapped entity. Set the supplied handled result before returning `AdviseResult.Handle`.
- Register application validation and repository advisors through the enumerable registrations. See [Update Pipeline](update-pipeline.md) for the update-side checks.

## See also

- [Mutation pipeline](../repository/mutation-pipeline.md)
- [Create and update wire requirements](aip-interactions.md#create-update-and-delete)
