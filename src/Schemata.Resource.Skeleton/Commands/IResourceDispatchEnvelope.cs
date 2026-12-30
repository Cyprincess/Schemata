#nullable enable

using Schemata.Abstractions.Resource;

namespace Schemata.Resource.Skeleton.Commands;

/// <summary>Identifies framework envelopes whose mutations settle an idempotency reservation.</summary>
public interface IResourceDispatchEnvelope
{
    /// <summary>The execution evidence for this invocation, excluded from the serialized request.</summary>
    ResourceDispatchExecution? Dispatch { get; set; }
}
