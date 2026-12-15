using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Core.Building;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Common.Errors;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Mapping.Skeleton;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Resource.Foundation.Models;

namespace Schemata.Resource.Foundation;

/// <summary>
///     Orchestrates standard CRUD operations including
///     <seealso href="https://google.aip.dev/131">AIP-131: Standard methods: Get</seealso>,
///     <seealso href="https://google.aip.dev/132">AIP-132: Standard methods: List</seealso>,
///     <seealso href="https://google.aip.dev/133">AIP-133: Standard methods: Create</seealso>,
///     <seealso href="https://google.aip.dev/134">AIP-134: Standard methods: Update</seealso>, and
///     <seealso href="https://google.aip.dev/135">AIP-135: Standard methods: Delete</seealso> by running an advisor
///     pipeline around each
///     step: operation-specific request advisor -> entity advisor -> persistence -> response
///     advisor.
/// </summary>
/// <typeparam name="TEntity">
///     The persistent entity type implementing <see cref="ICanonicalName" />.
/// </typeparam>
/// <typeparam name="TRequest">The request DTO for create/update operations.</typeparam>
/// <typeparam name="TDetail">The detail DTO returned from get, create, and update.</typeparam>
/// <typeparam name="TSummary">The summary DTO returned from list operations.</typeparam>
public sealed partial class ResourceOperationHandler<TEntity, TRequest, TDetail, TSummary>
    where TEntity : class, ICanonicalName
    where TRequest : class, ICanonicalName
    where TDetail : class, ICanonicalName
    where TSummary : class, ICanonicalName
{
    static ResourceOperationHandler() {
        ResourceLocalization.EnsureRegistered();
    }

    private readonly ISimpleMapper        _mapper;
    private readonly IRepository<TEntity> _repository;
    private readonly IServiceProvider     _sp;

    /// <summary>
    ///     Initializes a new instance with its required dependencies.
    /// </summary>
    /// <param name="sp">The <see cref="IServiceProvider" /> for resolving advisors and options.</param>
    /// <param name="repository">The entity repository.</param>
    /// <param name="mapper">The mapper for entity-DTO conversion.</param>
    public ResourceOperationHandler(IServiceProvider sp, IRepository<TEntity> repository, ISimpleMapper mapper) {
        _sp         = sp;
        _repository = repository;
        _mapper     = mapper;
    }

    private IDataProtector Protector => field ??= _sp
                                                 .GetRequiredService<IDataProtectionProvider>()
                                                 .CreateProtector(PageToken.ProtectionPurpose);

    /// <summary>
    ///     Creates the standard missing-resource exception for the target entity type.
    /// </summary>
    /// <param name="name">The requested resource name.</param>
    /// <returns>An exception carrying missing-resource error details.</returns>
    internal static NotFoundException ResourceNotFound(string? name) {
        return SchemataResourceErrors.NotFound<TEntity>(name);
    }

    private static NotFoundException CollectionNotFound() {
        return ResourceNotFound(ResourceNameDescriptor.ForType<TEntity>().Collection);
    }

    private TDetail RequireDetail(TDetail? detail) {
        if (detail is null) {
            throw new InvalidOperationException(
                $"Could not map '{typeof(TEntity).FullName}' to '{typeof(TDetail).FullName}'."
            );
        }

        return detail;
    }

    private TotalSizeMode ResolveTotalSizeMode() {
        var options = _sp.GetService<IOptions<SchemataResourceOptions>>()?.Value;
        if (options is null) {
            return TotalSizeMode.Exact;
        }

        var resource = _sp.GetService<ResourceRegistry>()?.GetResource(typeof(TEntity));
        if (resource is not null && resource.TotalSize is not TotalSizeMode.Default) {
            return resource.TotalSize;
        }

        return options.TotalSize is TotalSizeMode.Default ? TotalSizeMode.Exact : options.TotalSize;
    }

    private (int DefaultPageSize, int MaxPageSize) ResolvePagingPolicy() {
        var options  = _sp.GetService<IOptions<SchemataResourceOptions>>()?.Value;
        var pageSize = options?.DefaultPageSize ?? 25;
        var maxSize  = options?.MaxPageSize ?? 100;

        var resource = _sp.GetService<ResourceRegistry>()?.GetResource(typeof(TEntity));
        if (resource is not null) {
            if (resource.DefaultPageSize != 0) {
                pageSize = resource.DefaultPageSize;
            }

            if (resource.MaxPageSize != 0) {
                maxSize = resource.MaxPageSize;
            }
        }

        if (pageSize <= 0 || maxSize <= 0 || pageSize > maxSize || maxSize >= int.MaxValue) {
            throw new InvalidOperationException(
                $"The List paging policy for '{typeof(TEntity).FullName}' is invalid: default {pageSize}, "
              + $"maximum {maxSize}. Require 0 < default <= maximum, and a maximum below int.MaxValue so the look-ahead row cannot overflow."
            );
        }

        return (pageSize, maxSize);
    }

    private async Task ValidateCreateDryRunAsync(AdviceContext ctx, TEntity entity, CancellationToken ct) {
        var registered = ctx.ServiceProvider.GetServices<IRepositoryAddAdvisor<TEntity>>().ToList();
        var advisors   = new List<IRepositoryAddAdvisor<TEntity>>(registered.Count + 3);
        advisors.AddRange(registered);

        if (!registered.OfType<AdviceAddCanonicalName<TEntity>>().Any()) {
            advisors.Add(new AdviceAddCanonicalName<TEntity>());
        }

        if (!registered.OfType<AdviceAddValidation<TEntity>>().Any()) {
            advisors.Add(new AdviceAddValidation<TEntity>());
        }

        if (!registered.OfType<AdviceAddUniqueness<TEntity>>().Any()) {
            advisors.Add(new AdviceAddUniqueness<TEntity>());
        }

        var options = default(MutationOptions);
        foreach (var advisor in advisors.OrderBy(static a => a.Order)) {
            var result = await advisor.AdviseAsync(ctx, _repository, entity, options, ct);
            if (result != AdviseResult.Continue) {
                break;
            }
        }
    }

    private async Task ValidateUpdateDryRunAsync(AdviceContext ctx, TEntity entity, CancellationToken ct) {
        var registered = ctx.ServiceProvider.GetServices<IRepositoryUpdateAdvisor<TEntity>>().ToList();
        var advisors   = new List<IRepositoryUpdateAdvisor<TEntity>>(registered.Count + 1);
        advisors.AddRange(registered);

        if (!registered.OfType<AdviceUpdateValidation<TEntity>>().Any()) {
            advisors.Add(new AdviceUpdateValidation<TEntity>());
        }

        var options = default(MutationOptions);
        foreach (var advisor in advisors.OrderBy(static a => a.Order)) {
            var result = await advisor.AdviseAsync(ctx, _repository, entity, options, ct);
            if (result != AdviseResult.Continue) {
                break;
            }
        }
    }
}
