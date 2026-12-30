using Schemata.Flow.Skeleton.Models;

namespace Schemata.Flow.Skeleton.Runtime;

/// <summary>
///     A live catch selected in a fixed process graph during the current flow turn.
///     Keep the graph declaration in-process; transport requests carry identifiers instead.
/// </summary>
/// <param name="TokenName">Canonical name of the addressed token.</param>
/// <param name="ElementName">Name of the catch element within the graph.</param>
/// <param name="Definition">The declaration on that catch element.</param>
public sealed record FlowTriggerTarget(string TokenName, string ElementName, IEventDefinition Definition);
