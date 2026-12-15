using System;
using Microsoft.Extensions.DependencyInjection;

namespace Schemata.Entity.Repository;

/// <summary>
///     Strongly-typed builder passed to provider-specific repository source configuration callbacks,
///     allowing callers to register a native data-source factory and record explicit configuration
///     without scanning <see cref="IServiceCollection" />.
/// </summary>
public interface IRepositorySourceBuilder
{
    /// <summary>Gets the target service collection receiving source registrations.</summary>
    IServiceCollection Services { get; }

    /// <summary>Gets whether a provider source has been configured on this builder.</summary>
    bool HasSource { get; }

    /// <summary>Records that a native repository source for <paramref name="contextType" /> was configured.</summary>
    /// <param name="contextType">The native context type configured by the provider.</param>
    void MarkConfigured(Type contextType);
}

/// <summary>
///     Default <see cref="IRepositorySourceBuilder" /> backed by a target <see cref="IServiceCollection" />.
/// </summary>
public sealed class RepositorySourceBuilder(IServiceCollection services) : IRepositorySourceBuilder
{
    public IServiceCollection Services { get; } = services ?? throw new ArgumentNullException(nameof(services));

    public bool HasSource { get; private set; }

    public Type? ContextType { get; private set; }

    public void MarkConfigured(Type contextType) {
        ArgumentNullException.ThrowIfNull(contextType);
        ContextType = contextType;
        HasSource   = true;
    }
}
