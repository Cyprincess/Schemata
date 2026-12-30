#nullable enable
using System;

namespace Schemata.Expressions.Skeleton;

/// <summary>
///     Declares which expression constructs a backend can translate to its native query, so a
///     pushdown planner can split a parsed expression into a pushable part and a local residual.
///     Constructs not covered here are treated as non-pushable and evaluated locally.
/// </summary>
public sealed class ExpressionCapabilities
{
    /// <summary>
    ///     The syntactic capabilities common to relational query languages. A concrete backend
    ///     supplies <see cref="AcceptPredicate" /> when deciding which predicates to execute.
    /// </summary>
    public static ExpressionCapabilities Relational { get; } = new();

    /// <summary>Checks the backend's concrete translation of a syntactically eligible clause.</summary>
    public Func<IExpressionTree, bool>? AcceptPredicate { get; init; }

    /// <summary>
    ///     Gets whether comparison operators are translatable.
    /// </summary>
    public bool Comparison { get; init; } = true;

    /// <summary>
    ///     Gets whether boolean composition (and / or / not) is translatable.
    /// </summary>
    public bool Logical { get; init; } = true;

    /// <summary>
    ///     Gets whether field presence tests are translatable.
    /// </summary>
    public bool Presence { get; init; } = true;

    /// <summary>
    ///     Gets whether wildcard text matches are translatable to a LIKE form.
    /// </summary>
    public bool Wildcard { get; init; } = true;

    /// <summary>
    ///     Gets whether numeric arithmetic is translatable.
    /// </summary>
    public bool Arithmetic { get; init; } = true;

    /// <summary>
    ///     Gets whether membership tests against a collection are translatable.
    /// </summary>
    public bool Membership { get; init; } = true;

    /// <summary>
    ///     Gets whether substring match functions are translatable.
    /// </summary>
    public bool StringMatch { get; init; } = true;
}
