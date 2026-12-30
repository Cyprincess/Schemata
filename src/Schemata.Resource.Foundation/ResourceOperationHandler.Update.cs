using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Humanizer;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Advice;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Resource.Skeleton;
using Schemata.Security.Skeleton;
using Schemata.Mapping.Skeleton;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Validation.Skeleton;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Resource.Foundation;

public sealed partial class ResourceOperationHandler<TEntity, TRequest, TDetail, TSummary>
    where TEntity : class, ICanonicalName
    where TRequest : class, ICanonicalName
    where TDetail : class, ICanonicalName
    where TSummary : class, ICanonicalName
{
    /// <summary>
    ///     Updates a resource
    ///     per <seealso href="https://google.aip.dev/134">AIP-134: Standard methods: Update</seealso> through the full advisor
    ///     pipeline.
    ///     Authorization is checked before the entity is loaded
    ///     per <seealso href="https://google.aip.dev/211">AIP-211: Authorization checks</seealso>.
    ///     Uses field masks
    ///     per <seealso href="https://google.aip.dev/161">AIP-161: Field masks</seealso> when the request implements
    ///     <see cref="IUpdateMask" />.
    /// </summary>
    /// <param name="name">The resource name.</param>
    /// <param name="request">The update request DTO.</param>
    /// <param name="principal">The optional <see cref="ClaimsPrincipal" />.</param>
    /// <param name="ctx">The advisor context shared with the caller.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <param name="execution">
    ///     The identified dispatch execution carried from the idempotency wrap, or
    ///     <see langword="null" /> when the dispatch runs unidentified. Mutating dispatches commit through the
    ///     handler-owned unit of work and record transaction-completion evidence on a non-null execution.
    /// </param>
    /// <returns>An <see cref="UpdateResultBase{TDetail}" /> containing the updated detail DTO.</returns>
    public Task<UpdateResultBase<TDetail>> UpdateAsync(
        string                       name,
        TRequest                     request,
        ClaimsPrincipal?             principal,
        AdviceContext                ctx,
        CancellationToken?           ct,
        ResourceDispatchExecution?   execution = null
    ) {
        ct ??= CancellationToken.None;
        return UpdateCoreAsync(ctx, name, request, principal, ct.Value, execution);
    }

    /// <summary>
    ///     Runs update processing with an existing advisor context.
    /// </summary>
    /// <param name="ctx">The advisor context shared with the caller.</param>
    /// <param name="name">The resource name.</param>
    /// <param name="request">The update request DTO.</param>
    /// <param name="principal">The optional <see cref="ClaimsPrincipal" />.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <param name="execution">The identified dispatch execution, or <see langword="null" />.</param>
    /// <returns>An <see cref="UpdateResultBase{TDetail}" /> containing the updated detail DTO.</returns>
    internal async Task<UpdateResultBase<TDetail>> UpdateCoreAsync(
        AdviceContext                 ctx,
        string                        name,
        TRequest                      request,
        ClaimsPrincipal?              principal,
        CancellationToken             ct,
        ResourceDispatchExecution?    execution = null
    ) {
        var container = new ResourceRequestContainer<TEntity>();


        ResourceIdentifiers.Apply(container, name);

        var requestOutput = new HandledResponse<UpdateResultBase<TDetail>>();
        var requestResult = await HandledResponseRunner.RunAsync(
            requestOutput,
            () => Advisor.For<IResourceUpdateRequestAdvisor<TEntity, TRequest, TDetail>>()
                         .RunAsync(ctx, request, container, principal, requestOutput, ct), () => ResourceNotFound(name));
        if (requestResult is not null) {
            return requestResult;
        }

        var entity = await _repository.SingleOrDefaultAsync(
            q => container.Query(q), ct, new QueryOptions(IgnoreSoftDelete: true));

        if (entity is null) {
            // Entitlement-filtered null and physical absence are indistinguishable; authorize
            // the missing outcome before create-on-missing (whose create-side permissions still
            // run) or a NOT_FOUND — an unauthorized caller learns neither.
            if (!AnonymousAccess.IsAnonymous<TEntity>(nameof(Operations.Update))
             && _sp.GetKeyedService<ResourceAccessStage>(typeof(TEntity)) is { } access) {
                await access.FinalizeMissingAsync<TEntity, TRequest>(nameof(Operations.Update), request, name, principal, ct);
            }

            if (request is IAllowMissing { AllowMissing: true }) {
                return await CreateMissingAsync(ctx, name, request, principal, execution, ct);
            }

            throw ResourceNotFound(name);
        }

        var descriptor = ResourceNameDescriptor.ForType<TEntity>();
        descriptor.ClearParentProperties(request);

        var entityOutput = new HandledResponse<UpdateResultBase<TDetail>>();
        var entityResult = await HandledResponseRunner.RunAsync(
            entityOutput,
            () => Advisor.For<IResourceUpdateAdvisor<TEntity, TRequest, TDetail>>()
                         .RunAsync(ctx, request, entity, principal, entityOutput, ct), () => ResourceNotFound(name));
        if (entityResult is not null) {
            return entityResult;
        }

        var mask = (request as IUpdateMask)?.UpdateMask;
        if (mask is not null && string.IsNullOrWhiteSpace(mask)) {
            execution?.MarkNotWritten();
            if (request is IValidation { ValidateOnly: true }) {
                return new() { Detail = MapPreview(entity, Operations.Update) };
            }

            var detail = RequireDetail(_mapper.Map<TEntity, TDetail>(entity));
            ResourceDetailResponsePipelineAdvisor.SetEntityTag(ctx, entity, detail);
            return new ResourceDetailResponsePipelineAdvisor.AuthoritativeUpdateResult<TDetail> { Detail = detail };
        }

        IEnumerable<string> retainedFields = descriptor.HasParent
            ? ResourceSanitizePipelineAdvisor.UpdateSystemFields.Concat(descriptor.ParentProperties)
            : ResourceSanitizePipelineAdvisor.UpdateSystemFields;
        ResourceSanitizePipelineAdvisor.RetainSystemFields(
            entity,
            retainedFields,
            () => {
                if (mask is null) {
                    _mapper.Map(request, entity);
                } else if (mask.Trim() == Wildcards.Any) {
                    _mapper.Map(request, entity, AppDomainTypeCache.GetWritableProperties(typeof(TEntity)).Select(static p => p.Name));
                } else {
                    _mapper.Map(request, entity, ResolveMaskFields(mask));
                }
            });

        var mutation = _sp.GetRequiredService<IResourceMutation<TEntity>>();
        if (request is IValidation { ValidateOnly: true }) {
            var outcome = await mutation.ValidateAsync(entity, Operations.Update, ct);
            execution?.MarkNotWritten();
            return outcome == AdviseResult.Continue ? new() { Detail = MapPreview(entity, Operations.Update) } : new();
        }

        var transaction = _repository.Begin(mutation.GetIsolationLevel(Operations.Update));
        execution?.MarkReached();
        if (execution is not null) {
            transaction.AddCommitSink(CommitOrders.Repository - 1, _ => {
                execution.MarkCommitted();
                return Task.CompletedTask;
            });
            transaction.AddRollbackSink(execution.MarkRolledBack);
        }

        Exception? failure = null;
        UpdateResultBase<TDetail> response;
        try {
            response = await MutateUpdateAsync(mutation, entity, transaction, execution, ct);
            await transaction.CommitAsync(ct);
        } catch (Exception error) {
            failure = error;
            throw;
        } finally {
            try { await transaction.DisposeAsync(); }
            catch (Exception cleanup) when (failure is not null) { throw new AggregateException(failure, cleanup); }
        }

        return response;
    }

    private async Task<UpdateResultBase<TDetail>> MutateUpdateAsync(
        IResourceMutation<TEntity>  mutation,
        TEntity                     entity,
        IUnitOfWork                 transaction,
        ResourceDispatchExecution?  execution,
        CancellationToken           ct
    ) {
        var outcome = await mutation.UpdateAsync(entity, transaction, Operations.Update, ct);
        if (outcome == MutationResult.NoWrite) {
            // Nothing staged: an identified reservation releases and a retry re-runs deterministically.
            execution?.MarkNotWritten();
            return new();
        }

        var detail = RequireDetail(_mapper.Map<TEntity, TDetail>(entity));
        if (detail is IFreshness freshness) {
            freshness.EntityTag = null;
        }
        transaction.AddSavePreparation(() => {
            if (entity is IConcurrency source && detail is IConcurrency stamped) {
                stamped.Timestamp = source.Timestamp;
            }
        });

        return new() { Detail = detail };
    }

    private async Task<UpdateResultBase<TDetail>> CreateMissingAsync(
        AdviceContext                 ctx,
        string                        name,
        TRequest                      request,
        ClaimsPrincipal?              principal,
        ResourceDispatchExecution?    execution,
        CancellationToken             ct
    ) {
        var container = new ResourceRequestContainer<TEntity>();
        ResourceIdentifiers.Apply(container, name);
        var descriptor = ResourceNameDescriptor.ForType<TEntity>();
        request.CanonicalName = name;
        if (descriptor.HasParent && descriptor.ParseCanonicalName(name) is { } addressed) {
            var routeValues = new Dictionary<string, object?>(addressed.ParentValues.Count);
            foreach (var parent in addressed.ParentValues) routeValues[parent.Key] = parent.Value;
            descriptor.SetParentFromRouteValues(request, routeValues);
        }

        // The create stages answer with a create-shaped handled result; the update operation
        // projects the produced detail onto its own response envelope.
        var requestOutput = new HandledResponse<CreateResultBase<TDetail>>();
        var requestResult = await HandledResponseRunner.RunAsync(
            requestOutput,
            () => Advisor.For<IResourceCreateRequestAdvisor<TEntity, TRequest, TDetail>>()
                         .RunAsync(ctx, request, container, principal, requestOutput, ct), CollectionNotFound);
        if (requestResult is not null) {
            return AddressedResult(name, requestResult.Detail);
        }

        var entity = _mapper.Map<TRequest, TEntity>(request);
        if (entity is null) {
            throw new ValidationException([new() {
                Field       = nameof(request),
                Description = SchemataResources.GetResourceString(SchemataResources.INVALID_PAYLOAD),
                Reason      = SchemataResources.INVALID_PAYLOAD,
            }]);
        }
        AdviceApplyChildParent<TEntity, TRequest, TDetail>.Apply(request, entity);

        var entityOutput = new HandledResponse<CreateResultBase<TDetail>>();
        var entityResult = await HandledResponseRunner.RunAsync(
            entityOutput,
            () => Advisor.For<IResourceCreateAdvisor<TEntity, TRequest, TDetail>>()
                         .RunAsync(ctx, request, entity, principal, entityOutput, ct), CollectionNotFound);
        if (entityResult is not null) {
            return AddressedResult(name, entityResult.Detail);
        }

        var mutation = _sp.GetRequiredService<IResourceMutation<TEntity>>();
        if (request is IValidation { ValidateOnly: true }) {
            var outcome = await mutation.ValidateAsync(entity, Operations.Create, ct);
            execution?.MarkNotWritten();
            if (outcome != AdviseResult.Continue) {
                return new();
            }

            EnsureAddressedEntity(name, entity);
            return AddressedResult(name, MapPreview(entity, Operations.Create));
        }

        var transaction = _repository.Begin(mutation.GetIsolationLevel(Operations.Create));
        execution?.MarkReached();
        if (execution is not null) {
            transaction.AddCommitSink(CommitOrders.Repository - 1, _ => {
                execution.MarkCommitted();
                return Task.CompletedTask;
            });
            transaction.AddRollbackSink(execution.MarkRolledBack);
        }

        Exception? failure = null;
        UpdateResultBase<TDetail> response;
        try {
            response = await MutateMissingAsync(mutation, name, entity, transaction, execution, ct);
            await transaction.CommitAsync(ct);
        } catch (Exception error) {
            failure = error;
            throw;
        } finally {
            try { await transaction.DisposeAsync(); }
            catch (Exception cleanup) when (failure is not null) { throw new AggregateException(failure, cleanup); }
        }

        return response;
    }

    private async Task<UpdateResultBase<TDetail>> MutateMissingAsync(
        IResourceMutation<TEntity>  mutation,
        string                      name,
        TEntity                     entity,
        IUnitOfWork                 transaction,
        ResourceDispatchExecution?  execution,
        CancellationToken           ct
    ) {
        var outcome = await mutation.CreateAsync(entity, transaction, ct);
        if (outcome == MutationResult.NoWrite) {
            // Nothing staged: an identified reservation releases and a retry re-runs deterministically.
            execution?.MarkNotWritten();
            return new();
        }

        EnsureAddressedEntity(name, entity);
        var detail = RequireDetail(_mapper.Map<TEntity, TDetail>(entity));
        if (detail is IFreshness freshness) {
            freshness.EntityTag = null;
        }
        var response = AddressedResult(name, detail);
        transaction.AddSavePreparation(() => {
            if (entity is IConcurrency source && detail is IConcurrency stamped) {
                stamped.Timestamp = source.Timestamp;
            }
        });

        return response;
    }

    private static void EnsureAddressedEntity(string requested, TEntity entity) {
        var descriptor = ResourceNameDescriptor.ForType<TEntity>();
        var resolved = descriptor.Resolve(entity);
        if (!MatchesAddress(descriptor, requested, resolved)
         || !MatchesAddress(descriptor, resolved, entity.CanonicalName)
         || (entity is IChild { Parent: { Length: > 0 } parent } && parent != descriptor.ParentOf(resolved))) {
            throw InvalidAddressedIdentity(requested);
        }
    }

    private static UpdateResultBase<TDetail> AddressedResult(string requested, TDetail? detail) {
        if (detail is not null && !MatchesAddress(ResourceNameDescriptor.ForType<TEntity>(), requested, detail.CanonicalName)) {
            throw InvalidAddressedIdentity(requested);
        }

        return new() { Detail = detail };
    }

    private static bool MatchesAddress(ResourceNameDescriptor descriptor, string requested, string? actual) {
        if (actual == requested) {
            return true;
        }

        return actual is not null && descriptor.ParseCanonicalName(requested) is { } expected
            && descriptor.ParseCanonicalName(actual) is { } candidate
            && candidate.LeafName == expected.LeafName
            && expected.ParentValues.All(parent => candidate.ParentValues.GetValueOrDefault(parent.Key) == parent.Value);
    }

    private static InvalidArgumentException InvalidAddressedIdentity(string name) =>
        new(SchemataResources.INVALID_NAME, new Dictionary<string, string?> { ["name"] = name });

    private static List<string> ResolveMaskFields(string mask) {
        try {
            return MaskTree.FromWire(typeof(TEntity), mask, false, ResourceWireNameRules.ResolveClrName).LeafPaths().ToList();
        } catch (ArgumentException ex) {
            throw InvalidUpdateMaskPath(mask, ex.Message);
        }
    }

    private static ValidationException InvalidUpdateMaskPath(string path, string reason) {
        return new([
            new() {
                Field       = nameof(IUpdateMask.UpdateMask).Underscore(),
                Description = LocalizedMessageFormatter.FormatInvariant(
                    ResourceResources.INVALID_UPDATE_MASK,
                    new Dictionary<string, string?> { ["path"] = path, ["reason"] = reason }),
                Reason      = ResourceResources.INVALID_UPDATE_MASK,
            },
        ]);
    }
}
