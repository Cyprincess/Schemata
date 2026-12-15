namespace Schemata.Caching.Skeleton;

/// <summary>Default normalization returning the logical key unchanged.</summary>
public sealed class IdentityCacheKeyNormalizer : ICacheKeyNormalizer
{
    /// <summary>Shared identity normalizer instance.</summary>
    public static IdentityCacheKeyNormalizer Instance { get; } = new();

    public string Normalize(string key) { return key; }
}
