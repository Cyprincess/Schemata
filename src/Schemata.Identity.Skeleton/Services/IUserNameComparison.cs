namespace Schemata.Identity.Skeleton.Services;

/// <summary>An optional capability of the selected username normalizer for substring comparisons.</summary>
public interface IUserNameComparison
{
    /// <summary>Prepares a fragment for ordinal comparison against a normalized full username.</summary>
    string PrepareComparison(string input);
}
