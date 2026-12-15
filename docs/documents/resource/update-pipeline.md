# Update Pipeline

Update dispatches `UpdateResourceRequest<TEntity,TRequest,TDetail>` and returns `UpdateResultBase<TDetail>` internally. The envelope carries the target name independently of the request DTO.

## Where the code lives

- Update and validate-only: `src/Schemata.Resource.Foundation/ResourceOperationHandler.Update.cs`, `src/Schemata.Resource.Foundation/ResourceOperationHandler.cs`.
- Mask normalization and path validation: `src/Schemata.Resource.Foundation/Advisors/ResourceUpdateSanitizePipelineAdvisor.cs`, `src/Schemata.Mapping.Skeleton/MaskTree.cs`.

## Request, target and entity stages

1. Activated authentication and coarse authorization run before sanitize, validation and [idempotency](create-pipeline.md#idempotency). The sanitizer clears server-managed fields from the body, including the name, but leaves the freshness input. `WithoutUpdateValidation()` excludes the request validation wrap.
2. The handler applies name predicates from the envelope, runs the request-container advisors, then loads through the resulting query including any entitlement filter. It includes soft-deleted rows in that load. With authorization enabled, an absent result goes through the [missing-target policy](read-pipeline.md#access-and-missing-targets) before returning not found or entering create-on-missing.
3. For an existing target, the handler clears request parent properties. Entity advisors check instance access when activated, reject tombstones, and compare any supplied freshness tag before mapping. An advisor can return an explicit `HandledResponse` without reaching the default mutation path.
4. The handler maps the request, retaining system and structural parent fields on the entity. A live update opens a unit of work and invokes `IResourceMutation<TEntity>.UpdateAsync` to stage the write. It maps the detail before commit and copies the persisted concurrency stamp to a detail that implements `IConcurrency` during save preparation. `MutationResult.NoWrite` produces an empty result. The response wrap derives the output parent and sets `etag` if the provider supplies one.

## Field masks

`IUpdateMask.UpdateMask` is a comma-separated string on the request DTO. For the generated HTTP endpoint it comes from the JSON body; gRPC carries it as a string field. Paths are relative to the entity and resolve wire names to CLR properties.

| Input | Mapping of an existing target |
| --- | --- |
| Omitted or null | The mapper applies its full DTO-to-entity mapping. Omission does not infer which JSON or protobuf fields the client populated. |
| `*` | The mapper selects all writable entity properties. System and structural parent fields are retained on the target. |
| `full_name,age` | Only the selected fields map. Dotted paths can traverse objects; repeated fields may be selected as a whole, not traversed or indexed. |
| Empty or system-only | The mask selects no business fields. The live mutation path may still stage an update, so timestamps, concurrency stamps and committed effects can change. |

The sanitizer removes known system-field paths before validation. Unresolvable paths in the remaining mask fail with an `INVALID_UPDATE_MASK` field violation. Output-only protection covers the built-in system fields; enforce application-defined field mutability in the mapping or advisors. There is no generated read mask. See the [AIP comparison](aip-interactions.md#create-update-and-delete).

## Validation-only and create-on-missing

For an existing target, `IValidation.ValidateOnly` runs the configured repository update advisors and includes the entity validation advisor when absent. It returns an empty result before invoking the mutation owner or creating a transaction. It does not execute commit-time checks.

`IAllowMissing.AllowMissing` enters the create handler stages for an authorized missing target. The handler copies structural parent values from the addressed name and maps the full request without applying `update_mask`. It does not copy the leaf segment into the new entity's `Name`. Applications that expose this option must supply a naming policy matching the addressed name. This branch runs Create request-container and entity advisors, not a second Create dispatcher wrap chain. In validate-only mode it uses the same repository add checks as [Create](create-pipeline.md).

## Extension points

- Add `IResourceUpdateRequestAdvisor<TEntity,TRequest,TDetail>` to shape the target query.
- Add `IResourceUpdateAdvisor<TEntity,TRequest,TDetail>` for policy that needs the loaded entity.
- Add a closed `IRequestPipelineAdvisor<UpdateResourceRequest<TEntity,TRequest,TDetail>,UpdateResultBase<TDetail>>` for envelope-wide behavior.

## See also

- [Concurrency and freshness](../../guides/concurrency-and-freshness.md)
- [Mutation pipeline](../repository/mutation-pipeline.md)
