# Update Pipeline

Update dispatches `UpdateResourceRequest<TEntity,TRequest,TDetail>` and returns `UpdateResultBase<TDetail>` internally. The envelope carries the target name independently of the request DTO.

## Where the code lives

- Update and validate-only: `src/Schemata.Resource.Foundation/ResourceOperationHandler.Update.cs`, `src/Schemata.Resource.Foundation/ResourceOperationHandler.cs`.
- Mask normalization and path validation: `src/Schemata.Resource.Foundation/Advisors/ResourceUpdateSanitizePipelineAdvisor.cs`, `src/Schemata.Mapping.Skeleton/MaskTree.cs`.

## Request, target and entity stages

1. Activated authentication and coarse authorization run before sanitize, validation and [idempotency](create-pipeline.md#idempotency). The sanitizer clears server-managed fields from the body, including the name, but leaves the freshness input. `WithoutUpdateValidation()` excludes the request validation wrap.
2. The handler applies name predicates from the envelope, runs the request-container advisors, then loads through the resulting query including any entitlement filter. It includes soft-deleted rows in that load. With authorization enabled, an absent result goes through the [missing-target policy](read-pipeline.md#access-and-missing-targets) before returning not found or entering create-on-missing.
3. For an existing target, the handler clears request parent properties. Entity advisors check instance access when activated, reject tombstones, and compare any supplied freshness tag before mapping. An advisor can return an explicit `HandledResponse` without reaching the default mutation path.
4. For a mask that selects fields or an omitted mask, the handler maps the request, retaining system and structural parent fields on the entity. A live update opens a unit of work and invokes `IResourceMutation<TEntity>.UpdateAsync` to stage the write. It maps the detail before commit and copies the persisted concurrency stamp to a detail that implements `IConcurrency` during save preparation. `MutationResult.NoWrite` produces an empty result. After commit, the default handler uses the detail to compute `etag` when a provider is configured.

## Field masks

`IUpdateMask.UpdateMask` is a comma-separated string on the request DTO. For the generated HTTP endpoint it comes from the JSON body; gRPC carries it as a string field. Paths are relative to the entity and resolve wire names to CLR properties.

| Input | Mapping of an existing target |
| --- | --- |
| Omitted or null | Merge the DTO; null member values and blank strings leave the existing values in place. Omission does not infer which JSON or protobuf fields the client populated. |
| `*` | The mapper selects all writable entity properties. System and structural parent fields are retained on the target. |
| `full_name,age` | Only the selected fields map. Dotted paths can traverse objects; repeated fields may be selected as a whole, not traversed or indexed. |
| Empty or system-only | Return the current detail after the applicable request, access and freshness checks. Compute the response `etag` from the loaded entity, as in [Get](read-pipeline.md#get), even if the detail omits the concurrency stamp. An absent tag from the provider remains absent. The operation does not open a write unit, change timestamps or the concurrency stamp, or invoke mutation callbacks. |

The sanitizer removes known system-field paths before validation. Unresolvable paths in the remaining mask fail with an `INVALID_UPDATE_MASK` field violation. Output-only protection covers the built-in system fields; enforce application-defined field mutability in the mapping or advisors. There is no generated read mask. See the [AIP comparison](aip-interactions.md#create-update-and-delete).

## Validation-only and create-on-missing

For an existing target, `IValidation.ValidateOnly` and a nonempty or omitted mask use the selected owner's `ValidateAsync` with `Operations.Update` after mapping. The default owner runs the installed repository update advisors. A continuing outcome maps the candidate without the update time, concurrency stamp or ETag; a non-continuing outcome has no detail. An empty effective mask previews the unchanged entity after request and resource checks, with the same preview field omissions. Neither empty-mask path calls the mutation owner. See [validation](../validation.md) for preview limits.

`IAllowMissing.AllowMissing` enters the create handler stages for an authorized missing target. The handler copies structural parent values from the addressed name and maps the full request without applying `update_mask`. It does not copy the leaf segment into the new entity's `Name`. Applications that expose this option must supply a naming policy matching the addressed name. This branch runs Create request-container and entity advisors without a second Create dispatcher wrap chain. Preview uses the same selected-owner check with `Operations.Create` as [Create](create-pipeline.md) and returns its detail through the Update response envelope.

## Extension points

- Add `IResourceUpdateRequestAdvisor<TEntity,TRequest,TDetail>` to shape the target query.
- Add `IResourceUpdateAdvisor<TEntity,TRequest,TDetail>` for policy that needs the loaded entity.
- Add a closed `IRequestPipelineAdvisor<UpdateResourceRequest<TEntity,TRequest,TDetail>,UpdateResultBase<TDetail>>` for envelope-wide behavior.

The default handler and replacement-handler boundary derive the output parent before shaping freshness. A replacement handler or a request or entity advisor returning `Handle` can supply its own tag; for a live request, the framework fills a missing tag from the returned detail when a provider is registered. A dispatch pipeline advisor that bypasses the handler owns its response, including the parent and tag.

## See also

- [Concurrency and freshness](../../guides/concurrency-and-freshness.md)
- [Mutation pipeline](../repository/mutation-pipeline.md)
