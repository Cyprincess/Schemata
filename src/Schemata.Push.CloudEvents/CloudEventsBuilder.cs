using System;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Push.Foundation.Builders;

namespace Schemata.Push.CloudEvents;

/// <summary>Configures CloudEvents bindings on an existing <see cref="SchemataPushBuilder" />.</summary>
public sealed class CloudEventsBuilder
{
    internal CloudEventsBuilder(SchemataPushBuilder push) {
        Push = push ?? throw new ArgumentNullException(nameof(push));
    }

    /// <summary>The underlying Push builder.</summary>
    public SchemataPushBuilder Push { get; }

    /// <summary>Host Schemata options shared with the Push builder.</summary>
    public SchemataOptions Schemata => Push.Schemata;

    /// <summary>Service collection receiving CloudEvents registrations.</summary>
    public IServiceCollection Services => Push.Services;

    /// <summary>Registers an ordered CloudEvents capability feature on the host builder.</summary>
    public void AddFeature<T>()
        where T : ISimpleFeature {
        Push.AddFeature<T>();
    }
}
