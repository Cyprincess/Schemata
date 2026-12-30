using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Resource;
using Schemata.Entity.Repository;
using Schemata.Expressions.Skeleton;
using Schemata.Insight.Foundation.Execution;
using Schemata.Insight.Foundation.Materialization;
using Schemata.Insight.Foundation.Planning;
using Schemata.Insight.Foundation.Security;
using Schemata.Insight.Skeleton.Drivers;
using Schemata.Insight.Skeleton.Plan;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Insight.Skeleton;

namespace Schemata.Insight.Foundation.Drivers;

/// <summary>
///     A repository-backed source registered under a source name. Each binding owns its concrete
///     entity and projection so the driver can lower and execute against a closed generic surface.
/// </summary>
internal abstract class RepositorySource
{
    /// <summary>The public row type materialized by <see cref="ExecuteAsync" />.</summary>
    public abstract Type PublicType { get; }

    /// <summary>
    ///     Lowers the subtree, resolves an execution scope, and streams the projected rows. The caller
    ///     owns the returned result's lifetime.
    /// </summary>
    public abstract ValueTask<ISourceResult> ExecuteAsync(
        IServiceProvider    services,
        SubPlan             plan,
        QueryInsightRequest request,
        ClaimsPrincipal?    principal,
        CancellationToken   ct = default);
}

/// <summary>
///     A repository source whose projection is fixed at registration time. The row-level entitlement
///     applies against the entity query before projection; pushed filters and ordering compose into
///     the backend query, and the residual half of each filter evaluates locally against the
///     projected rows.
/// </summary>
/// <typeparam name="TEntity">The repository's row type.</typeparam>
/// <typeparam name="TPublic">The shape materialized into rows.</typeparam>
internal sealed class RepositorySource<TEntity, TPublic>(Expression<Func<TEntity, TPublic>> projection) : RepositorySource
    where TEntity : class
    where TPublic : class {
    private readonly Expression<Func<TEntity, TPublic>> _projection = projection;

    public override Type PublicType => typeof(TPublic);

    public override async ValueTask<ISourceResult> ExecuteAsync(
        IServiceProvider    services,
        SubPlan             plan,
        QueryInsightRequest request,
        ClaimsPrincipal?    principal,
        CancellationToken   ct = default
    ) {
        var scope = services.CreateAsyncScope();
        try {
            var provider = scope.ServiceProvider;

            Expression<Func<TEntity, bool>>? entitlement = null;
            if (plan.EnforceSecurity) {
                entitlement = await InsightSecurityGate.AuthorizeAsync<TEntity>(request, principal, provider, ct);
            }

            var shape    = Lower(plan.Root);
            var repo     = provider.GetRequiredService<IRepository<TEntity>>();
            var compiled = CompileFilters(shape, provider, repo as IExpressionPredicateProvider<TEntity>, plan.SourceAlias);
            Func<IQueryable<TPublic>, IOrderedQueryable<TPublic>>? order = null;
            if (shape.OrderKeys is { } keys) {
                var compiler = provider.GetRequiredService<IOrderCompiler>();
                try {
                    order = compiler.CompileOrder<TPublic>(keys, plan.SourceAlias);
                } catch (ArgumentException ex) {
                    throw new InsightValidationException(InsightConstants.Reasons.InvalidArgument, SchemataResources.INVALID_ORDER_BY, innerException: ex);
                }
            }

            IQueryable<TPublic> Query(IQueryable<TEntity> source) {
                if (entitlement is not null) source = source.Where(entitlement);
                var projected = source.Select(_projection);
                foreach (var pushed in compiled.PushedExpressions) {
                    projected = projected.Where(pushed);
                }

                return order is null ? projected : order(projected);
            }

            var page = compiled.Residuals.Count == 0 ? plan.Page : null;
            int? count = page?.Mode is TotalSizeMode.Exact or TotalSizeMode.Estimated
                ? await repo.CountAsync<TPublic>(Query, ct)
                : null;
            var rows = repo.ListAsync<TPublic>(query => {
                var projected = Query(query);
                if (page?.Limit.Skip is > 0 and var skip) projected = projected.Skip(skip);
                if (page?.Limit.Take is { } take) projected = projected.Take(take);
                return projected;
            }, ct);
            var materialized = Materialize(compiled.ResidualCap is { } cap ? LocalPipelineExecutor.Scan(rows, cap, ct) : rows,
                                           compiled.Residuals, shape.Items, plan.SourceAlias, ct);
            var schema = SchemaBuilder.For(typeof(TPublic),
                shape.Items.Any(item => item.Kind == SelectionKind.Nested) ? [] : shape.Items, plan.SourceAlias);

            return new RepositorySourceResult(materialized, schema, scope) { Page = page is null ? null : new(count) };
        } catch {
            await scope.DisposeAsync();
            throw;
        }
    }

    private CompiledFilters CompileFilters(PlanShape shape, IServiceProvider provider, IExpressionPredicateProvider<TEntity>? backend, string alias) {
        var pushedExpressions = new List<Expression<Func<TPublic, bool>>>(shape.Filters.Length);
        var residuals         = new List<Func<TPublic, bool>>(shape.Filters.Length);
        var residualCap       = int.MaxValue;
        var options           = provider.GetRequiredService<IOptions<SchemataInsightOptions>>().Value;

        // The validator admitted this plan against the source alias, so the alias root binds to
        // the compiled row instead of a member lookup.
        var compile = new ExpressionCompileOptions { ContextAlias = alias };

        foreach (var filter in shape.Filters) {
            var resolved = InsightLanguagePolicy.Require(options, provider, filter.Predicate.Language);
            var compiler = provider.GetRequiredKeyedService<IExpressionCompiler>(resolved.Language);

            var predicate = Compile(filter.Predicate.Tree);
            if (Prepare(predicate) is { } prepared) {
                pushedExpressions.Add(prepared);
                continue;
            }

            if (resolved.Filtering is not FilteringMode.Residual) {
                throw new InsightValidationException(InsightConstants.Reasons.InvalidExpression, SchemataResources.INVALID_EXPRESSION,
                    new Dictionary<string, string?> { ["0"] = "filter" });
            }

            if (backend is not null
             && provider.GetKeyedService<IExpressionPushdownPlanner>(resolved.Language) is { } planner) {
                var preparedByTree = new Dictionary<IExpressionTree, Expression<Func<TPublic, bool>>>();
                var capabilities = new ExpressionCapabilities {
                    AcceptPredicate = candidate => {
                        if (Prepare(Compile(candidate)) is not { } preparedCandidate) {
                            return false;
                        }

                        preparedByTree[candidate] = preparedCandidate;
                        return true;
                    },
                };
                var plan = planner.Plan(filter.Predicate.Tree, capabilities, typeof(TPublic));
                if (plan is { Pushed: { } pushed, Residual: { } residual }
                 && (preparedByTree.GetValueOrDefault(pushed) ?? Prepare(Compile(pushed))) is { } preparedPushdown) {
                    pushedExpressions.Add(preparedPushdown);
                    predicate = Compile(residual);
                }
            }

            residuals.Add(ExpressionCache.GetOrAddDelegate(predicate));
            residualCap = Math.Min(residualCap, resolved.MaxResidualScanRows);

            Expression<Func<TPublic, bool>> Compile(IExpressionTree candidate) => compiler.Compile<TPublic, bool>(candidate, compile);
        }

        return new(pushedExpressions, residuals, residuals.Count > 0 ? residualCap : null);

        Expression<Func<TPublic, bool>>? Prepare(Expression<Func<TPublic, bool>> predicate) => backend?.Prepare(predicate, _projection);
    }

    private static async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> Materialize(
        IAsyncEnumerable<TPublic>                         rows,
        IReadOnlyList<Func<TPublic, bool>>                residuals,
        ImmutableArray<SelectionItem>                     items,
        string                                            alias,
        [EnumeratorCancellation] CancellationToken       ct
    ) {
        await foreach (var row in rows.WithCancellation(ct)) {
            if (residuals.All(residual => residual(row))) {
                yield return RowMaterializer.ToRow(row, items, alias);
            }
        }
    }

    private sealed record CompiledFilters(
        IReadOnlyList<Expression<Func<TPublic, bool>>> PushedExpressions,
        IReadOnlyList<Func<TPublic, bool>>             Residuals,
        int?                                           ResidualCap);

    private static PlanShape Lower(PlanNode root) {
        var filters = ImmutableArray.CreateBuilder<FilterNode>();
        IReadOnlyList<OrderKey>? order = null;
        List<OrderKey>? combined = null;
        var items = ImmutableArray<SelectionItem>.Empty;

        Visit(root);
        return new(filters.ToImmutable(), combined ?? order, items);

        void Visit(PlanNode node) {
            switch (node) {
                case SelectionNode selection:
                    Visit(selection.Input);
                    items = selection.Items;
                    break;
                case OrderNode orderNode:
                    // The outer sort has priority; earlier sorts break ties within it.
                    if (order is null) {
                        order = orderNode.Keys;
                    } else {
                        combined ??= [..order];
                        combined.AddRange(orderNode.Keys);
                    }

                    Visit(orderNode.Input);
                    break;
                case FilterNode filter:
                    Visit(filter.Input);
                    filters.Add(filter);
                    break;
                case SourceNode:
                    break;
                default:
                    throw new InsightValidationException(InsightConstants.Reasons.Unimplemented,
                        InsightResources.INSIGHT_NODE_UNSUPPORTED,
                        new Dictionary<string, string?> { ["node"] = node.GetType().Name });
            }
        }
    }

    private sealed record PlanShape(
        ImmutableArray<FilterNode>    Filters,
        IReadOnlyList<OrderKey>?      OrderKeys,
        ImmutableArray<SelectionItem> Items);
}
