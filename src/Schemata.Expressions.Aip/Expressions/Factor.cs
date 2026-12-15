using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Linq.Expressions;
using Parlot;
using Schemata.Expressions.Aip.Operations;

namespace Schemata.Expressions.Aip.Expressions;

/// <summary>
///     Represents one or more AIP terms joined by OR.
/// </summary>
public class Factor : LogicalBase
{
    /// <summary>
    ///     Creates an OR factor from the first term and additional terms.
    /// </summary>
    public Factor(TextPosition position, Term term, IReadOnlyCollection<Term>? terms) {
        Position = position;
        var builder = ImmutableArray.CreateBuilder<Term>(1 + (terms?.Count ?? 0));
        builder.Add(term);
        if (terms is not null) {
            builder.AddRange(terms);
        }

        Terms = builder.MoveToImmutable();
    }

    /// <summary>
    ///     Gets the terms joined by this factor.
    /// </summary>
    public IReadOnlyList<Term> Terms { get; }

    public override IEnumerable<IToken> Tokens => Terms;

    public override ExpressionType Operator => ExpressionType.OrElse;

    public override TextPosition Position   { get; }
    public override bool         IsConstant => Terms.All(t => t.IsConstant);

    public override string? ToString() {
        return Terms.Count > 1 ? $"[OR {string.Join(" ", Terms)}]" : Terms.FirstOrDefault()?.ToString();
    }
}
