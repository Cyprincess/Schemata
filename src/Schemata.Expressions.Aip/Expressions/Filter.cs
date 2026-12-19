using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Linq.Expressions;
using Parlot;
using Schemata.Expressions.Aip.Operations;
using Schemata.Expressions.Skeleton;

namespace Schemata.Expressions.Aip.Expressions;

/// <summary>
///     Represents a complete AIP-160 filter expression.
/// </summary>
public class Filter : LogicalBase, IArg, ISimple, IExpressionTree
{
    /// <summary>
    ///     Creates a filter from the first sequence and additional AND sequences.
    /// </summary>
    public Filter(TextPosition position, Sequence sequence, IReadOnlyCollection<Sequence>? sequences) {
        Position = position;
        var builder = ImmutableArray.CreateBuilder<Sequence>(1 + (sequences?.Count ?? 0));
        builder.Add(sequence);
        if (sequences is not null) {
            builder.AddRange(sequences);
        }

        Sequences = builder.MoveToImmutable();
    }

    private Filter(IReadOnlyList<Sequence> sequences, string source, TextPosition position) {
        Position  = position;
        Sequences = sequences;
        Source    = source;
    }

    /// <summary>
    ///     Gets the sequences joined by this filter.
    /// </summary>
    public IReadOnlyList<Sequence> Sequences { get; }

    /// <summary>
    ///     The original filter source this tree was parsed from. Compiler caching keys on the
    ///     tree's structural fingerprint instead.
    /// </summary>
    public string Source { get; init; } = string.Empty;

    internal Filter WithSource(string source) => new(Sequences, source, Position);

    public override IEnumerable<IToken> Tokens => Sequences;

    public override ExpressionType Operator => ExpressionType.AndAlso;

    #region IArg Members

    public override TextPosition Position { get; }

    public override bool IsConstant => Sequences.All(s => s.IsConstant);

    #endregion

    #region IExpressionTree Members

    public string Language => ExpressionLanguages.Aip;

    #endregion

    public override string? ToString() {
        return Sequences.Count > 1 ? $"[AND {string.Join(" ", Sequences)}]" : Sequences.FirstOrDefault()?.ToString();
    }
}
