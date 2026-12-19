using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using Parlot;
using Schemata.Expressions.Aip.Expressions;
using Schemata.Expressions.Aip.Operations;
using Schemata.Expressions.Aip.Values;
using Schemata.Expressions.Skeleton;

namespace Schemata.Expressions.Aip;

/// <summary>
///     Parses and compiles AIP-160 filter expressions.
/// </summary>
public sealed class AipCompiler : IExpressionCompiler, IEquiJoinKeyProvider
{
    #region IExpressionCompiler Members

    public string Language => ExpressionLanguages.Aip;

    public IExpressionTree Parse(string source) {
        if (source is null) {
            throw new ArgumentNullException(nameof(source));
        }

        var key = ExpressionCacheKey.Create(Language, source, null, null, null);
        return ExpressionCache.GetOrAddTree(key, () => {
            try {
                var filter = AipParser.Filter.Parse(source);
                if (filter is null) {
                    throw new ExpressionException("Invalid AIP filter.");
                }

                return filter.WithSource(source);
            } catch (ParseException ex) {
                throw new ExpressionException(ex.Message, ex);
            }
        });
    }

    public Expression<Func<TContext, TResult>> Compile<TContext, TResult>(
        IExpressionTree           tree,
        ExpressionCompileOptions? options = null
    ) {
        if (tree is not Filter filter) {
            throw new ArgumentException("Tree must be an AIP filter.", nameof(tree));
        }

        try {
            var key = ExpressionCacheKey.Create(Language, AipTreeFingerprint.Compute(filter), typeof(TContext), typeof(TResult), AipBuiltInFunctions.Fingerprint(options));
            return ExpressionCache.GetOrAddExpression(key, () => {
                var visitor = new AipCompileVisitor(typeof(TContext), options);
                var body    = visitor.Visit(filter);

                if (body.Type != typeof(TResult)) {
                    body = Expression.Convert(body, typeof(TResult));
                }

                return Expression.Lambda<Func<TContext, TResult>>(body, visitor.Parameter);
            });
        } catch (ParseException ex) {
            throw new ExpressionException(ex.Message, ex);
        }
    }

    #endregion

    IReadOnlyList<EquiJoinKey> IEquiJoinKeyProvider.GetEqualityKeys(IExpressionTree tree) {
        var keys = new List<EquiJoinKey>();
        return tree is Filter filter && Collect(filter) ? keys : [];

        bool Collect(Filter expression) {
            foreach (var sequence in expression.Sequences) {
                foreach (var factor in sequence.Factors) {
                    if (factor.Terms.Count != 1 || factor.Terms[0] is not { Modifier: null, Simple: var simple }) return false;
                    if (simple is Filter nested && Collect(nested)) continue;
                    if (simple is not Restriction {
                        Comparator: Equal,
                        Comparable: Member { Value: Text left, Fields: [Text leftMember] },
                        Arg: Member { Value: Text right, Fields: [Text rightMember] }
                    }) return false;
                    keys.Add(new(left.Value, leftMember.Value, right.Value, rightMember.Value));
                }
            }

            return true;
        }
    }
}
