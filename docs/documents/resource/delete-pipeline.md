# Delete Pipeline

Delete dispatches `DeleteResourceRequest<TEntity,TDetail>` and returns `DeleteResultBase<TDetail>` internally. The request carries the canonical target, optional `etag` and `allow_missing`.

## Where the code lives

- Target load, freshness and mutation: `src/Schemata.Resource.Foundation/ResourceOperationHandler.Delete.cs`, `src/Schemata.Resource.Foundation/Advisors/AdviceDeleteFreshness.cs`, `src/Schemata.Entity.Repository/ResourceMutation.cs`.
- Soft delete and action registration: `src/Schemata.Entity.Repository/Advisors/AdviceRemoveSoftDelete.cs`, `src/Schemata.Resource.Foundation/Extensions/ServiceCollectionExtensions.cs`.

## Target and entity stages

1. Activated authentication and coarse authorization wrap the handler. The handler applies name predicates, runs request-container advisors, and loads the row with `QueryOptions(IgnoreSoftDelete: true)`. Entitlement predicates still apply.
2. An absent row goes through the [missing-target policy](read-pipeline.md#access-and-missing-targets) when authorization is active. An authorized missing request returns empty success if `allow_missing` is true, otherwise not found.
3. A loaded row goes through entity advisors, including instance access and freshness when active. With the default freshness advisor, a supplied tag that differs from the stored tag fails with `ABORTED`. After these checks, an existing tombstone is treated as absent for `allow_missing`; otherwise it returns not found. The original `DeleteTime` stays unchanged.
4. The handler owns the unit of work and invokes `IResourceMutation<TEntity>.DeleteAsync`. The default repository advisor implements soft delete by staging an update to `DeleteTime`. A soft delete maps the detail before commit; save preparation copies the concurrency stamp if both types implement the trait. Hard delete and a mutation with `MutationResult.NoWrite` produce an empty result. The detail wrap applies parent and freshness shaping when present.

The transport references describe the [HTTP status](http-transport.md#routing-and-method-mapping) and [gRPC result type](grpc-transport.md#routing-and-method-mapping). The generic Delete request has no `force` cascade. Applications must supply child-resource checks and any explicit cascade behavior.

## Built-in soft-delete methods

For an `ISoftDelete` entity, an unrestricted operation list includes `undelete`, `expunge` and `purge`. A restricted list must explicitly include each built-in operation. Use [Custom Methods](custom-methods.md#built-in-actions-and-operations) for their request, authorization, scheduler and result contracts.

## Extension points

- Add `IResourceDeleteRequestAdvisor<TEntity,TDetail>` for query-container policy.
- Add `IResourceDeleteAdvisor<TEntity,TDetail>` for policy that needs the loaded row.
- Add a closed `IRequestPipelineAdvisor<DeleteResourceRequest<TEntity,TDetail>,DeleteResultBase<TDetail>>` for envelope-wide policy.

## See also

- [Mutation pipeline](../repository/mutation-pipeline.md)
- [Delete wire requirements](aip-interactions.md#create-update-and-delete)
