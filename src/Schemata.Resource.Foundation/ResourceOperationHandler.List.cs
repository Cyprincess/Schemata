using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Linq.Expressions;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Humanizer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Core.Building;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Advice;
using Schemata.Common;
using Schemata.Expressions.Skeleton;
using Schemata.Entity.Repository;
using Schemata.Mapping.Skeleton;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Resource.Foundation.Models;
using Schemata.Resource.Skeleton;

namespace Schemata.Resource.Foundation;

public sealed partial class ResourceOperationHandler<TEntity, TRequest, TDetail, TSummary>
    where TEntity : class, ICanonicalName
    where TRequest : class, ICanonicalName
    where TDetail : class, ICanonicalName
    where TSummary : class, ICanonicalName
{
    private static readonly string CollectionIdentity = $"{typeof(TEntity).Assembly.GetName().Name}:{typeof(TEntity).FullName}";

    /// <summary>
    ///     Lists resources with filtering
    ///     per <seealso href="https://google.aip.dev/160">AIP-160: Filtering</seealso>, ordering, and pagination
    ///     per <seealso href="https://google.aip.dev/158">AIP-158: Pagination</seealso> through the full advisor pipeline.
    /// </summary>
    /// <param name="request">The list request with filter, order, paging, and parent parameters.</param>
    /// <param name="principal">The optional <see cref="ClaimsPrincipal" />.</param>
    /// <param name="ctx">The advisor context shared with the caller.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>A <see cref="ListResultBase{TEntity,TSummary}" /> with summaries and an optional next page token.</returns>
    public async Task<ListResultBase<TEntity, TSummary>> ListAsync(
        ListRequest        request,
        ClaimsPrincipal?   principal,
        AdviceContext      ctx,
        CancellationToken? ct
    ) {
        ct ??= CancellationToken.None;

        var container = new ResourceRequestContainer<TEntity>();
        var parent    = request.Parent;
        ResourceIdentifiers.ApplyParent(container, parent);

        var requestOutput = new HandledResponse<ListResultBase<TEntity, TSummary>>();
        var requestResult = await HandledResponseRunner.RunAsync(
            requestOutput,
            () => Advisor.For<IResourceListRequestAdvisor<TEntity, TSummary>>()
                         .RunAsync(ctx, request, container, principal, requestOutput, ct.Value), CollectionNotFound);
        if (requestResult is not null) {
            return requestResult;
        }

        var caller = ProtectedContinuationCaller.Bind(principal);

        var token = PageToken.FromString(request.PageToken, Protector)
                 ?? new PageToken {
                        Collection  = CollectionIdentity,
                        Parent      = parent,
                        Filter      = request.Filter,
                        Language    = request.Language,
                        OrderBy     = request.OrderBy,
                        ShowDeleted = request.ShowDeleted,
                        Caller      = caller,
                    };
        if (token.Collection != CollectionIdentity
         || token.Caller != caller
         || token.Parent != parent
         || token.Filter != request.Filter
         || token.Language != request.Language
         || token.OrderBy != request.OrderBy
         || token.ShowDeleted != request.ShowDeleted) {
            throw new ValidationException([new() {
                Field       = nameof(request.PageToken).Underscore(),
                Description = SchemataResources.GetResourceString(SchemataResources.INVALID_PAGE_TOKEN),
                Reason      = SchemataResources.INVALID_PAGE_TOKEN,
            }]);
        }

        var (defaultPageSize, maxPageSize) = ResolvePagingPolicy();

        if (request.PageSize is < 0) {
            throw new ValidationException([new() {
                Field       = nameof(request.PageSize).Underscore(),
                Description = ResourceResources.GetResourceString(ResourceResources.INVALID_PAGE_SIZE),
                Reason      = ResourceResources.INVALID_PAGE_SIZE,
            }]);
        }

        if (request.PageSize.HasValue) {
            token.PageSize = request.PageSize.Value;
        }

        // A continuation that omits page_size keeps the token's effective size, still subject
        // to the current maximum; an explicit zero adopts the effective default. The skip
        // offset is unaffected, so a shrunk continuation page resumes exactly where the
        // previous page ended.
        if (token.PageSize <= 0) {
            token.PageSize = defaultPageSize;
        } else if (token.PageSize > maxPageSize) {
            token.PageSize = maxPageSize;
        }

        if (request.Skip.HasValue) {
            try {
                token.Skip = checked(token.Skip + request.Skip.Value);
            } catch (OverflowException) {
                throw new ValidationException([new() {
                    Field       = nameof(request.PageToken).Underscore(),
                    Description = SchemataResources.GetResourceString(SchemataResources.INVALID_PAGE_TOKEN),
                    Reason      = SchemataResources.INVALID_PAGE_TOKEN,
                }]);
            }
        }

        if (token.Skip < 0) {
            token.Skip = 0;
        }

        Func<TEntity, bool>? residual = null;
        ResolvedLanguage?    resolved = null;
        if (!string.IsNullOrWhiteSpace(request.Filter)) {
            resolved = ResolveFilterLanguage(request.Language);
            var compiler = _sp.GetRequiredKeyedService<IExpressionCompiler>(resolved.Language);
            IExpressionTree tree;
            try {
                tree = compiler.Parse(request.Filter);
            } catch (Exception ex) when (ex is ExpressionException or ArgumentException) {
                throw PurgeFilter.InvalidFilter();
            }

            var predicate = Compile(tree);
            var provider = _repository as IExpressionPredicateProvider<TEntity>;
            if (provider?.Prepare(predicate) is { } prepared) {
                container.ApplyWhere(prepared);
            } else if (resolved.Filtering is FilteringMode.Residual) {
                if (provider is not null
                 && _sp.GetKeyedService<IExpressionPushdownPlanner>(resolved.Language) is { } planner) {
                    var capabilities = new ExpressionCapabilities {
                        AcceptPredicate = candidate => provider.Prepare(Compile(candidate)) is not null,
                    };
                    var plan = planner.Plan(tree, capabilities, typeof(TEntity));
                    if (plan is { Pushed: { } pushed, Residual: { } remainder }
                     && provider.Prepare(Compile(pushed)) is { } preparedPushdown) {
                        container.ApplyWhere(preparedPushdown);
                        predicate = Compile(remainder);
                    }
                }

                residual = ExpressionCache.GetOrAddDelegate(predicate);
            } else {
                throw PurgeFilter.InvalidFilter();
            }

            Expression<Func<TEntity, bool>> Compile(IExpressionTree candidate) {
                try {
                    return compiler.Compile<TEntity, bool>(candidate);
                } catch (Exception ex) when (ex is ExpressionException or ArgumentException) {
                    throw PurgeFilter.InvalidFilter();
                }
            }
        }

        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? order = null;
        if (!string.IsNullOrWhiteSpace(request.OrderBy)) {
            ValidationException InvalidOrderBy() {
                return new([new() {
                    Field       = nameof(request.OrderBy).Underscore(),
                    Description = string.Format(SchemataResources.GetResourceString(SchemataResources.INVALID_EXPRESSION), "order_by"),
                    Reason      = SchemataResources.INVALID_ORDER_BY,
                }]);
            }

            var compiler = _sp.GetService<IOrderCompiler>();
            if (compiler is null) {
                throw InvalidOrderBy();
            }

            try {
                order = compiler.CompileOrder<TEntity>(request.OrderBy);
            } catch (ArgumentException) {
                throw InvalidOrderBy();
            }
        }

        container.ApplyOrdering(KeyOrdering<TEntity>.Compose(order));

        var options = new QueryOptions(IgnoreSoftDelete: request.ShowDeleted is true);

        List<TSummary> summaries;
        bool           hasMore;
        int?           totalSize;

        if (residual is null) {
            totalSize = ResolveTotalSizeMode() switch {
                TotalSizeMode.None => null,
                TotalSizeMode.Estimated => await _repository.EstimateCountAsync(q => container.Query(q), ct.Value, options) switch {
                    null => null,
                    < 0 => throw new InvalidOperationException("A count estimate cannot be negative."),
                    var estimate => (int)Math.Min(estimate.Value, int.MaxValue),
                },
                var _ => await _repository.CountAsync(q => container.Query(q), ct.Value, options),
            };

            // The extra look-ahead row detects a following page; AIP-158 forbids a
            // next_page_token when the collection is exhausted, and counting cannot be
            // relied on once total_size becomes optional.
            container.ApplyPaginating(token, 1);

            var source = await _repository.ListAsync(q => container.Query(q), ct.Value, options)
                                          .ToListAsync(ct.Value);
            hasMore = source.Count > token.PageSize;
            if (hasMore) {
                source.RemoveAt(source.Count - 1);
            }

            summaries = new(source.Count);
            foreach (var entity in source) {
                if (_mapper.Map<TEntity, TSummary>(entity) is { } summary) {
                    summaries.Add(summary);
                }
            }
        } else {
            var mode = ResolveTotalSizeMode();
            if (resolved is not { } language) {
                throw new InvalidOperationException("A residual page requires a resolved expression language.");
            }

            // The residual runs locally over the pushed superset, so paging and an exact total are
            // computed after the residual rather than in the backend query.
            var superset = _repository.ListAsync(q => container.Query(q), ct.Value, options);
            (List<TEntity> Page, bool HasMore, int? Total) scan;
            try {
                scan = await ResidualPage.ScanAsync(
                    superset, residual, token.Skip, token.PageSize, language.MaxResidualScanRows,
                    mode is TotalSizeMode.Exact, ct.Value);
            } catch (ResidualScanLimitExceededException ex) {
                throw new FailedPreconditionException([
                    new PreconditionViolation {
                        Type        = ResourceNameDescriptor.ForType<TEntity>().Singular,
                        Subject     = nameof(ExpressionLanguageOptions.MaxResidualScanRows),
                        Description = ex.Message,
                    },
                ]);
            }

            totalSize = scan.Total;

            summaries = new(scan.Page.Count);
            foreach (var entity in scan.Page) {
                var summary = _mapper.Map<TEntity, TSummary>(entity);
                if (summary is not null) {
                    summaries.Add(summary);
                }
            }

            hasMore = scan.HasMore;
        }

        string? nextPageToken = null;
        if (hasMore) {
            try {
                token.Skip = checked(token.Skip + token.PageSize);
            } catch (OverflowException) {
                throw new ValidationException([new() {
                    Field       = nameof(request.PageToken).Underscore(),
                    Description = SchemataResources.GetResourceString(SchemataResources.INVALID_PAGE_TOKEN),
                    Reason      = SchemataResources.INVALID_PAGE_TOKEN,
                }]);
            }

            nextPageToken = token.ToString(Protector);
        }

        return new() {
            TotalSize = totalSize, Entities = summaries.ToImmutableArray(), NextPageToken = nextPageToken,
        };
    }

    private ResolvedLanguage ResolveFilterLanguage(string? requested) {
        var profile = _sp.GetService<IOptions<SchemataResourceOptions>>()?.Value.Expressions
                   ?? new ExpressionLanguageProfile();
        try {
            return ExpressionLanguageResolver.Resolve(profile, requested, n => _sp.GetKeyedService<ExpressionLanguageDescriptor>(n));
        } catch (UnknownExpressionLanguageException) {
            throw new ValidationException([new() {
                Field       = nameof(ListRequest.Language).Underscore(),
                Description = string.Format(SchemataResources.GetResourceString(SchemataResources.INVALID_EXPRESSION), "language"),
                Reason      = ResourceResources.INVALID_FILTER,
            }]);
        }
    }
}
