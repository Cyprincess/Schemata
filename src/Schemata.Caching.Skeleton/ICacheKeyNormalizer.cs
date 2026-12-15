namespace Schemata.Caching.Skeleton;

/// <summary>Synchronous pure transformation applied to every logical cache key before backend dispatch.</summary>
public interface ICacheKeyNormalizer
{
    string Normalize(string key);
}
