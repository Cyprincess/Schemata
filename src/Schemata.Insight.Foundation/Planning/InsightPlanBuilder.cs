#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Expressions.Skeleton;
using Schemata.Insight.Skeleton.Catalog;
using Schemata.Insight.Skeleton.Models;
using Schemata.Insight.Skeleton.Plan;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Insight.Skeleton;

namespace Schemata.Insight.Foundation.Planning;

/// <summary>
///     Resolves sources and joins, applies transformations in request order, and validates the
///     projected fields before execution. Nested collections have their own transformation pipelines.
/// </summary>
public sealed class InsightPlanBuilder
{
    private readonly IReadOnlyList<IInsightSourceCatalog> _catalogs;
    private readonly SchemataInsightOptions               _options;
    private readonly IServiceProvider                     _services;

    /// <summary>Creates the plan builder.</summary>
    /// <param name="catalogs">The source catalogs, highest priority first; a name resolves against the first that knows it.</param>
    /// <param name="services">The provider resolving keyed compilers and the order compiler.</param>
    /// <param name="options">The Insight options (enabled expression languages).</param>
    public InsightPlanBuilder(
        IEnumerable<IInsightSourceCatalog> catalogs,
        IServiceProvider                   services,
        IOptions<SchemataInsightOptions>   options
    ) {
        _catalogs = catalogs.ToList();
        _services = services;
        _options  = options.Value;
    }

    /// <summary>Builds the logical plan for the request.</summary>
    /// <param name="request">The query request.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The root plan node.</returns>
    public async ValueTask<PlanNode> BuildAsync(QueryInsightRequest request, CancellationToken ct) {
        if (request.Sources.Count == 0) {
            throw new InsightValidationException(InsightConstants.Reasons.InvalidArgument, InsightResources.INSIGHT_AT_LEAST_ONE_SOURCE);
        }

        var configs  = new Dictionary<string, SourceConfig>(StringComparer.Ordinal);
        var subtrees = new Dictionary<string, PlanNode>(StringComparer.Ordinal);
        foreach (var binding in request.Sources) {
            if (binding is null || string.IsNullOrWhiteSpace(binding.Alias)) throw InvalidField("sources.alias");
            if (string.IsNullOrWhiteSpace(binding.Name)) throw InvalidField("sources.name");
            if (configs.ContainsKey(binding.Alias)) {
                throw new InsightValidationException(InsightConstants.Reasons.InvalidArgument,
                                                    InsightResources.INSIGHT_ALIAS_DUPLICATE, new Dictionary<string, string?> { ["alias"] = binding.Alias });
            }

            var config = await ResolveAsync(binding.Name, ct);
            if (config is null) {
                throw new InsightValidationException(
                    InsightConstants.Reasons.UnknownSourceName,
                    InsightResources.INSIGHT_UNKNOWN_SOURCE,
                    new Dictionary<string, string?> { ["name"] = binding.Name }
                );
            }

            configs[binding.Alias]  = config;
            subtrees[binding.Alias] = new SourceNode(binding.Alias, config) {
                SourceSet = ImmutableHashSet.Create(binding.Alias),
            };
        }

        var node = FoldJoins(request, subtrees);

        foreach (var transform in request.Transformations) {
            node = ApplyTransform(node, transform, request, node.SourceSet, false);
        }

        node = new SelectionNode(node, BuildSelections(request.Selections, request, configs)) { SourceSet = node.SourceSet };

        var plan = new LimitNode(node, request.Skip, request.PageSize) { SourceSet = node.SourceSet };
        return new PublicPlanValidator(_services).Bind(plan);
    }

    // Resolves a name against the catalogs in priority order, returning the first match.
    private async ValueTask<SourceConfig?> ResolveAsync(string name, CancellationToken ct) {
        foreach (var catalog in _catalogs) {
            var config = await catalog.ResolveAsync(name, ct);
            if (config is not null) {
                return config;
            }
        }

        return null;
    }

    private PlanNode FoldJoins(QueryInsightRequest request, Dictionary<string, PlanNode> subtrees) {
        foreach (var join in request.Joins) {
            if (join is null || join.Kind is JoinKind.Unspecified || !Enum.IsDefined(join.Kind)) {
                throw new InsightValidationException(InsightConstants.Reasons.InvalidArgument, InsightResources.INSIGHT_JOIN_KIND_REQUIRED);
            }

            if (string.IsNullOrWhiteSpace(join.Left)) throw InvalidField("joins.left");
            if (string.IsNullOrWhiteSpace(join.Right)) throw InvalidField("joins.right");
            if (join.On is not { } predicate || string.IsNullOrWhiteSpace(predicate.Source)) throw InvalidField("joins.on.source");

            var left  = Subtree(subtrees, join.Left);
            var right = Subtree(subtrees, join.Right);
            if (ReferenceEquals(left, right)) {
                throw new InsightValidationException(InsightConstants.Reasons.InvalidArgument,
                                                    InsightResources.INSIGHT_JOIN_ALREADY_JOINED,
                                                    new Dictionary<string, string?> {
                                                        ["left"] = join.Left,
                                                        ["right"] = join.Right,
                                                    });
            }

            var merged = new JoinNode(left, right, join.Kind, ParsePredicate(predicate, request)) {
                SourceSet = left.SourceSet.Union(right.SourceSet),
            };
            foreach (var alias in merged.SourceSet) {
                subtrees[alias] = merged;
            }
        }

        var root = subtrees[request.Sources[0].Alias];
        if (root.SourceSet.Count != request.Sources.Count) {
            throw new InsightValidationException(InsightConstants.Reasons.InvalidArgument,
                                                InsightResources.INSIGHT_JOIN_ALL_CONNECTED);
        }

        return root;
    }

    private static PlanNode Subtree(Dictionary<string, PlanNode> subtrees, string alias) {
        return subtrees.TryGetValue(alias, out var node)
            ? node
            : throw new InsightValidationException(InsightConstants.Reasons.InvalidArgument, InsightResources.INSIGHT_JOIN_ALIAS_UNKNOWN, new Dictionary<string, string?> { ["alias"] = alias });
    }

    private PlanNode ApplyTransform(
        PlanNode                 input,
        TransformationSpec       transform,
        QueryInsightRequest      request,
        ImmutableHashSet<string> sourceSet,
        bool                     allowLimit
    ) {
        if (transform is null ||
            (transform.Filter is null ? 0 : 1) + (transform.Compute is { Count: > 0 } ? 1 : 0) +
            (transform.GroupBy is null ? 0 : 1) + (transform.OrderBy is null ? 0 : 1) +
            (transform.Top is null ? 0 : 1) + (transform.Skip is null ? 0 : 1) != 1) {
            throw new InsightValidationException(InsightConstants.Reasons.InvalidArgument, InsightResources.INSIGHT_TRANSFORM_ONE_OPERATION);
        }

        if (transform.Filter is { } filter) {
            if (string.IsNullOrWhiteSpace(filter.Source)) throw InvalidField("filter.source");
            return new FilterNode(input, ParsePredicate(filter, request)) { SourceSet = sourceSet };
        }

        if (transform.OrderBy is { } orderBy) {
            IReadOnlyList<OrderKey> keys;
            try {
                keys = _services.GetRequiredService<IOrderCompiler>().Parse(orderBy);
            } catch (ArgumentException ex) {
                throw new InsightValidationException(InsightConstants.Reasons.InvalidArgument, SchemataResources.INVALID_ORDER_BY, innerException: ex);
            }

            if (keys.Count == 0) {
                throw new InsightValidationException(InsightConstants.Reasons.InvalidArgument, SchemataResources.INVALID_ORDER_BY);
            }

            return new OrderNode(input, keys) { SourceSet = sourceSet };
        }

        if (transform.Compute is { Count: > 0 } compute) {
            var fields = ImmutableArray.CreateBuilder<ComputedField>(compute.Count);
            foreach (var field in compute) {
                if (field is null || string.IsNullOrWhiteSpace(field.Alias)) throw InvalidField("compute.alias");
                if (field.Expression is not { } expression || string.IsNullOrWhiteSpace(expression.Source)) {
                    throw InvalidField("compute.expression.source");
                }

                fields.Add(new(field.Alias, ParseValue(expression, request)));
            }

            return new ComputeNode(input, fields.MoveToImmutable()) { SourceSet = sourceSet };
        }

        if (transform.GroupBy is { } group) {
            if (group.Keys.IsDefault || group.Aggregations.IsDefault) throw InvalidField("group_by");
            foreach (var key in group.Keys) {
                if (string.IsNullOrWhiteSpace(key)) throw InvalidField("group_by.keys");
            }

            var aggregations = ImmutableArray.CreateBuilder<Aggregation>(group.Aggregations.Length);
            foreach (var aggregation in group.Aggregations) {
                if (aggregation is null) throw InvalidField("group_by.aggregations");
                if (aggregation.Function is AggregationFunction.Unspecified || !Enum.IsDefined(aggregation.Function)) {
                    throw InvalidField("group_by.aggregations.function");
                }
                if (string.IsNullOrWhiteSpace(aggregation.Alias)) throw InvalidField("group_by.aggregations.alias");
                if (aggregation.Function != AggregationFunction.Count && string.IsNullOrWhiteSpace(aggregation.Field)) {
                    throw InvalidField("group_by.aggregations.field");
                }

                aggregations.Add(new(aggregation.Alias, aggregation.Function, aggregation.Field));
            }

            return new GroupNode(input, group.Keys, aggregations.MoveToImmutable()) { SourceSet = sourceSet };
        }

        if (transform.Top is < 0) throw InvalidField("top");
        if (transform.Skip is < 0) throw InvalidField("skip");
        if (!allowLimit) {
            throw new InsightValidationException(InsightConstants.Reasons.Unimplemented, InsightResources.INSIGHT_TOP_SKIP_UNSUPPORTED);
        }

        return new LimitNode(input, transform.Skip, transform.Top) { SourceSet = sourceSet };
    }

    private static InsightValidationException InvalidField(string field) =>
        new(InsightConstants.Reasons.InvalidArgument, SchemataResources.INVALID_ARGUMENT,
            new Dictionary<string, string?> { ["field"] = field });

    private ParsedExpression ParsePredicate(InsightExpression expression, QueryInsightRequest request) {
        return Parse(expression, request, ExpressionKind.Predicate);
    }

    private ParsedExpression ParseValue(InsightExpression expression, QueryInsightRequest request) {
        return Parse(expression, request, ExpressionKind.Value);
    }

    private ParsedExpression Parse(InsightExpression expression, QueryInsightRequest request, ExpressionKind kind) {
        var language = InsightLanguagePolicy.Require(_options, _services, expression.Language ?? request.Language).Language;
        var compiler = _services.GetKeyedService<IExpressionCompiler>(language);
        if (compiler is null) {
            throw new InsightValidationException(
                InsightConstants.Reasons.UnknownExpressionLanguage,
                InsightResources.INSIGHT_EXPRESSION_LANGUAGE_UNKNOWN,
                new Dictionary<string, string?> { ["language"] = language }
            );
        }

        if (kind is ExpressionKind.Value) {
            var descriptor = _services.GetKeyedService<ExpressionLanguageDescriptor>(language);
            if (descriptor is null || !descriptor.SupportsValues) {
                throw new InsightValidationException(InsightConstants.Reasons.ExpressionLanguageNotValueCapable,
                                                    InsightResources.INSIGHT_EXPRESSION_NOT_VALUE_CAPABLE,
                                                    new Dictionary<string, string?> { ["language"] = language });
            }
        }

        try {
            return new(compiler.Parse(expression.Source), language, kind);
        } catch (Exception ex) when (ex is ExpressionException or ArgumentException) {
            throw new InsightValidationException(InsightConstants.Reasons.InvalidExpression, InsightResources.INSIGHT_EXPRESSION_INVALID,
                new Dictionary<string, string?> { ["expression"] = expression.Source }, ex);
        }
    }

    private ImmutableArray<SelectionItem> BuildSelections(
        IList<SelectionSpec>                      selections,
        QueryInsightRequest                       request,
        IReadOnlyDictionary<string, SourceConfig> configs
    ) {
        var items = ImmutableArray.CreateBuilder<SelectionItem>(selections.Count);

        foreach (var selection in selections) {
            if (selection is null) throw InvalidField("selections");

            if (selection.Selections.Count > 0) {
                items.Add(BuildNested(selection, request, configs));
                continue;
            }

            if (selection.Transformations.Count > 0) {
                throw new InsightValidationException(InsightConstants.Reasons.InvalidArgument,
                                                    InsightResources.INSIGHT_FLAT_SELECTION_TRANSFORMATIONS);
            }

            if (selection.Expression is { } expression) {
                var alias = selection.Alias;
                if (alias is null) {
                    throw new InsightValidationException(
                        InsightConstants.Reasons.InvalidArgument,
                        InsightResources.INSIGHT_SELECTION_ALIAS_REQUIRED
                    );
                }

                items.Add(new(alias, SelectionKind.Expression, null, ParseValue(expression, request), [], null));
                continue;
            }

            if (string.IsNullOrWhiteSpace(selection.Field)) {
                throw new InsightValidationException(InsightConstants.Reasons.InvalidArgument, InsightResources.INSIGHT_SELECTION_FIELD_REQUIRED);
            }

            var fieldAlias = selection.Alias ?? LastSegment(selection.Field);
            items.Add(new(fieldAlias, SelectionKind.Field, selection.Field, null, [], null));
        }

        return items.ToImmutable();
    }

    private SelectionItem BuildNested(
        SelectionSpec                             selection,
        QueryInsightRequest                       request,
        IReadOnlyDictionary<string, SourceConfig> configs
    ) {
        if (string.IsNullOrWhiteSpace(selection.Field)) {
            throw new InsightValidationException(InsightConstants.Reasons.InvalidArgument,
                                                InsightResources.INSIGHT_NESTED_FIELD_REQUIRED);
        }

        var config      = ParentConfig(selection.Field, configs);
        var childAlias  = ChildAlias(selection.Selections, selection.Field);
        var childConfig = config with {
            Params = new Dictionary<string, object?>(config.Params) { ["navigation"] = LastSegment(selection.Field) },
        };
        var childSet  = ImmutableHashSet.Create(childAlias);
        var childMap  = new Dictionary<string, SourceConfig>(StringComparer.Ordinal) { [childAlias] = childConfig };

        PlanNode node = new SourceNode(childAlias, childConfig) { SourceSet = childSet };
        foreach (var transform in selection.Transformations) {
            node = ApplyTransform(node, transform, request, childSet, true);
        }

        var childItems = BuildSelections(selection.Selections, request, childMap);
        node = new SelectionNode(node, childItems) { SourceSet = childSet };

        var alias = selection.Alias ?? LastSegment(selection.Field);
        return new(alias, SelectionKind.Nested, selection.Field, null, childItems, node);
    }

    private static SourceConfig ParentConfig(string field, IReadOnlyDictionary<string, SourceConfig> configs) {
        var dot = field.IndexOf('.');
        if (dot >= 0 && configs.TryGetValue(field[..dot], out var byAlias)) {
            return byAlias;
        }

        if (configs.Count == 1) {
            foreach (var config in configs.Values) {
                return config;
            }
        }

        throw new InsightValidationException(InsightConstants.Reasons.InvalidArgument,
                                            InsightResources.INSIGHT_NESTED_ALIAS_UNKNOWN, new Dictionary<string, string?> { ["field"] = field });
    }

    private static string ChildAlias(IList<SelectionSpec> selections, string field) {
        foreach (var child in selections) {
            if (child?.Field is { } path && path.IndexOf('.') is var dot and >= 0) {
                return path[..dot];
            }
        }

        return LastSegment(field);
    }

    private static string LastSegment(string path) {
        var index = path.LastIndexOf('.');
        return index < 0 ? path : path[(index + 1)..];
    }
}
