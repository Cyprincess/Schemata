using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Parlot;
using Schemata.Expressions.Cel.Expressions;
using Schemata.Expressions.Skeleton;

namespace Schemata.Expressions.Cel;

/// <summary>
///     Parses and compiles Common Expression Language expressions.
/// </summary>
public sealed class CelCompiler : IExpressionCompiler, IEquiJoinKeyProvider
{
    private static readonly MethodInfo IsTrueMethod =
        typeof(CelValues).GetMethod(nameof(CelValues.IsTrue), [typeof(object)])
        ?? throw new InvalidOperationException("Missing CEL truth test.");

    #region IExpressionCompiler Members

    public string Language => ExpressionLanguages.Cel;

    public IExpressionTree Parse(string source) {
        if (source is null) {
            throw new ArgumentNullException(nameof(source));
        }

        var key = ExpressionCacheKey.Create(Language, source, null, null, null);
        return ExpressionCache.GetOrAddTree(key, () => {
            try {
                var node = CelParser.Expression.Parse(source);
                if (node is null) {
                    throw new ExpressionException("Invalid CEL expression.");
                }

                node.Source = source;
                return node;
            } catch (ParseException ex) {
                throw new ExpressionException(ex.Message, ex);
            }
        });
    }

    public Expression<Func<TContext, TResult>> Compile<TContext, TResult>(
        IExpressionTree           tree,
        ExpressionCompileOptions? options = null
    ) {
        if (tree is not CelNode node) {
            throw new ArgumentException("Tree must be a CEL node.", nameof(tree));
        }

        try {
            var fingerprint = CelTreeFingerprint.Compute(node, out var cacheable);
            Expression<Func<TContext, TResult>> CompileTree() {
                var visitor = new CelCompileVisitor(typeof(TContext), options);
                var body    = visitor.Visit(node);
                if (visitor.RequiresValueSemantics && (typeof(TResult) == typeof(bool) || typeof(TResult) == typeof(object))) {
                    visitor = new CelCompileVisitor(typeof(TContext), options, preserveErrors: true);
                    body = visitor.Visit(node);
                }

                if (visitor.ValueMode && typeof(TResult) == typeof(bool)) {
                    body = Expression.Call(IsTrueMethod, body.Type == typeof(object) ? body : Expression.Convert(body, typeof(object)));
                } else if (body.Type != typeof(TResult)) {
                    body = Expression.Convert(body, typeof(TResult));
                }

                return Expression.Lambda<Func<TContext, TResult>>(body, visitor.Parameter);
            }

            if (!cacheable) {
                return CompileTree();
            }

            var key = ExpressionCacheKey.Create(Language, fingerprint, typeof(TContext), typeof(TResult), Fingerprint(options));
            return ExpressionCache.GetOrAddExpression(key, CompileTree);
        } catch (ParseException ex) {
            throw new ExpressionException(ex.Message, ex);
        }
    }

    #endregion

    IReadOnlyList<EquiJoinKey> IEquiJoinKeyProvider.GetEqualityKeys(IExpressionTree tree) {
        var keys = new List<EquiJoinKey>();
        return Collect(tree) ? keys : [];

        bool Collect(IExpressionTree node) {
            switch (node) {
                case CelBinary { Operator: "&&" } conjunction:
                    return Collect(conjunction.Left) && Collect(conjunction.Right);
                case CelBinary {
                    Operator: "==",
                    Left: CelMember { Target: CelIdentifier left } leftMember,
                    Right: CelMember { Target: CelIdentifier right } rightMember
                }:
                    keys.Add(new(left.Name, leftMember.Member, right.Name, rightMember.Member));
                    return true;
                default:
                    return false;
            }
        }
    }

    private static string Fingerprint(ExpressionCompileOptions? options) {
        return ExpressionCompileOptions.Fingerprint(options, "qualified-members-v2");
    }
}
