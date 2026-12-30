using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Builders;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.StateMachine.Extensions;

namespace Schemata.Tests.FlowTransport;

public sealed class OriginalFlow : ProcessDefinition
{
    public OriginalFlow() { this.Start().Go(Review); this.During(Review).End(); }
    public UserTask Review { get; init; } = null!;
}

public sealed class ReplacementFlow : ProcessDefinition
{
    public ReplacementFlow() { this.Start().Go(Review); this.During(Review).Go(Second); this.During(Second).End(); }
    public UserTask Review { get; init; } = null!;
    public UserTask Second { get; init; } = null!;
}
