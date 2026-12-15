using System.Collections;
using System.Collections.Generic;

namespace Schemata.Core.Building;

public enum ResourcePipelineStage
{
    CreateValidation,
    UpdateValidation,
    Freshness,
    CreateIdempotency,
    UpdateIdempotency,
    MethodIdempotency,
}

public sealed class ResourcePipelineStageOptions
{
    private readonly HashSet<ResourcePipelineStage> _excluded = [];
    private readonly ReadOnlyStageSet               _readOnly;

    public ResourcePipelineStageOptions() {
        _readOnly = new(_excluded);
    }

    public IReadOnlySet<ResourcePipelineStage> Excluded => _readOnly;

    public bool IsEnabled(ResourcePipelineStage stage) => !_excluded.Contains(stage);

    internal void Exclude(ResourcePipelineStage stage) => _excluded.Add(stage);

    private sealed class ReadOnlyStageSet(HashSet<ResourcePipelineStage> inner) : IReadOnlySet<ResourcePipelineStage>
    {
        public int Count => inner.Count;

        public bool Contains(ResourcePipelineStage item) => inner.Contains(item);

        public IEnumerator<ResourcePipelineStage> GetEnumerator() => inner.GetEnumerator();

        public bool IsProperSubsetOf(IEnumerable<ResourcePipelineStage> other) => inner.IsProperSubsetOf(other);

        public bool IsProperSupersetOf(IEnumerable<ResourcePipelineStage> other) => inner.IsProperSupersetOf(other);

        public bool IsSubsetOf(IEnumerable<ResourcePipelineStage> other) => inner.IsSubsetOf(other);

        public bool IsSupersetOf(IEnumerable<ResourcePipelineStage> other) => inner.IsSupersetOf(other);

        public bool Overlaps(IEnumerable<ResourcePipelineStage> other) => inner.Overlaps(other);

        public bool SetEquals(IEnumerable<ResourcePipelineStage> other) => inner.SetEquals(other);

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
