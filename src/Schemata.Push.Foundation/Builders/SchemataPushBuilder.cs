using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Core.Features;
using Schemata.Push.Foundation.Features;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Advisors;
using Schemata.Push.Skeleton.Entities;
using Schemata.Security.Skeleton;

namespace Schemata.Push.Foundation.Builders;

/// <summary>
///     Fluent builder for the Push feature, closed on the host-selected subscription entity.
///     Registers delivery transports, target resolvers, and content codecs.
/// </summary>
public sealed class SchemataPushBuilder : IResourceBuilder
{
    /// <summary>Initializes the builder bound to the given options and service collection.</summary>
    public SchemataPushBuilder(SchemataOptions schemata, IServiceCollection services)
        : this(schemata, services, typeof(SchemataPushSubscription)) { }

    internal SchemataPushBuilder(SchemataOptions schemata, IServiceCollection services, Type subscriptionType) {
        Schemata         = schemata;
        Services         = services;
        SubscriptionType = subscriptionType;
        var registrations = Schemata.Get<Dictionary<IResourceBuilder, ResourceSecurityRegistration>>(nameof(ResourceSecurityRegistration)) ?? new();
        Schemata.Set(nameof(ResourceSecurityRegistration), registrations);
        registrations[this] = new(
            s => PushAuthorizationRegistration.AddPushAuthentication(s, SubscriptionType),
            s => PushAuthorizationRegistration.AddPushAuthorization(s, SubscriptionType),
            scheme => Schemata.Set(PushAuthorizationRegistration.AuthenticationSchemeKey, scheme));
    }

    /// <inheritdoc />
    public SchemataOptions Schemata { get; }

    /// <summary>Service collection that receives push registrations.</summary>
    public IServiceCollection Services { get; }

    /// <summary>The subscription entity type the Push feature is closed on.</summary>
    public Type SubscriptionType { get; }

    /// <summary>Adds a feature to the Schemata configuration.</summary>
    public void AddFeature<T>()
        where T : ISimpleFeature {
        AddFeature(typeof(T));
    }

    /// <summary>Adds a feature by its runtime type to the Schemata configuration.</summary>
    public void AddFeature(Type type) {
        Schemata.AddFeature(type);
    }

    /// <summary>Registers a scoped transport for subscriptions owned by this provider.</summary>
    public SchemataPushBuilder AddTransport<TTransport>(string provider)
        where TTransport : class, IPushTransport {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        Services.TryAddEnumerable(ServiceDescriptor.KeyedScoped<IPushTransport, TTransport>(provider));
        return this;
    }

    /// <summary>Enables bounded exponential backoff for confirmed transient failures in queued or scheduled deliveries.</summary>
    public SchemataPushBuilder UseDeliveryBackoff(PushBackoff backoff) {
        ArgumentNullException.ThrowIfNull(backoff);
        backoff.Validate();
        Schemata.Set(DeliveryBackoffFeature.BackoffKey, backoff);
        AddFeature<DeliveryBackoffFeature>();
        return this;
    }

    /// <summary>Adds a delivery filter to the ordered advice chain.</summary>
    public SchemataPushBuilder AddDeliveryAdvisor<TAdvisor>()
        where TAdvisor : class, IPushDeliveryAdvisor {
        Services.TryAddEnumerable(ServiceDescriptor.Scoped<IPushDeliveryAdvisor, TAdvisor>());
        return this;
    }

    /// <summary>Adds an observer for each completed target outcome.</summary>
    public SchemataPushBuilder AddDeliveryObserver<TObserver>()
        where TObserver : class, IPushDeliveryObserver {
        Services.TryAddEnumerable(ServiceDescriptor.Scoped<IPushDeliveryObserver, TObserver>());
        return this;
    }

    /// <summary>Registers a third-party interpretation of a named custom audience.</summary>
    public SchemataPushBuilder AddCustomTargets<TResolver>(string provider, string kind)
        where TResolver : class, IPushTargetResolver {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        Services.TryAddKeyedScoped<IPushTargetResolver, TResolver>((provider, kind));
        return this;
    }
}
