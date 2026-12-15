namespace Schemata.Entity.Repository;

/// <summary>
///     Exposes the hashed identity of the physical data source a repository or native unit of
///     work executes against. Before a repository adopts a unit of work's context, the provider
///     compares source keys — the fixed <see cref="RepositoryBinding" /> namespace is folded
///     into the hash — so contexts targeting different databases or tenant bindings cannot
///     share a native transaction.
/// </summary>
public interface IRepositorySource
{
    /// <summary>
    ///     Gets the hashed source key. The key is a SHA-256 digest over the provider name, the
    ///     physical data-source fingerprint (or the owning factory's identity for ephemeral
    ///     sources), and the binding namespace; it never contains cleartext credentials.
    /// </summary>
    string SourceKey { get; }
}

/// <summary>
///     Provides a factory-bound physical data-source identity without constructing a live
///     database context, allowing repositories and units of work from distinct factory instances
///     targeting the same physical source to validate enlistment without creating idle connections.
/// </summary>
public interface IRepositorySourceIdentity
{
    /// <summary>
    ///     Returns the source key for <paramref name="binding" />, or <see langword="null" />
    ///     when identity can only be established from an instantiated context.
    /// </summary>
    string? TryGetIdentity(RepositoryBinding binding);
}
