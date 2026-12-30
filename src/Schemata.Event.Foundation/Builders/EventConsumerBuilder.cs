using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.Skeleton;

namespace Schemata.Event.Foundation.Builders;

/// <summary>Fluent builder for configuring one event consumption scope.</summary>
public sealed class EventConsumerBuilder
{
    private readonly HashSet<string>                                          _kinds  = new(StringComparer.Ordinal);
    private readonly List<(string Name, Action<EventConsumptionScope> Install)> _scopes = [];

    internal EventConsumerBuilder(IServiceCollection services) { Services = services; }

    /// <summary>The underlying service collection the builder writes to.</summary>
    public IServiceCollection Services { get; }

    /// <summary>Enables dynamic subscription matching for <paramref name="kind"/> in this consumption scope.</summary>
    public EventConsumerBuilder MatchDynamic(string kind) {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        _kinds.Add(kind);
        return this;
    }

    /// <summary>
    ///     Registers a named consumption scope whose frozen <see cref="EventConsumptionScope"/> is
    ///     delivered to <paramref name="install"/> once this consumer configuration delegate finishes.
    /// </summary>
    public EventConsumerBuilder ConfigureScope(string name, Action<EventConsumptionScope> install) {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(install);
        _scopes.Add((name, install));
        return this;
    }

    /// <summary>Selects the local in-process consumption scope for this configuration.</summary>
    public EventConsumerBuilder UseInProcess() {
        return ConfigureScope(EventConsumptionScope.LocalName, scope => {
            Services.Replace(ServiceDescriptor.Singleton(new LocalEventConsumptionScope(scope)));
        });
    }

    internal void Build() {
        var kinds = _kinds.Count == 0
            ? FrozenSet<string>.Empty
            : _kinds.ToFrozenSet(StringComparer.Ordinal);
        foreach (var (name, install) in _scopes) {
            install(new(name, kinds));
        }
    }
}
