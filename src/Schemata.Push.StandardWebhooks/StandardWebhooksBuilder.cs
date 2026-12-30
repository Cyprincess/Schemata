using System;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Push.Foundation.Builders;
using Schemata.Push.Foundation.Jobs;
using Schemata.Push.StandardWebhooks.Features;

namespace Schemata.Push.StandardWebhooks;

/// <summary>
///     Fluent builder for configuring Standard Webhooks capabilities on an existing
///     <see cref="SchemataPushBuilder" /> via ordered features.
/// </summary>
public sealed class StandardWebhooksBuilder
{
    internal StandardWebhooksBuilder(SchemataPushBuilder push) {
        Push = push ?? throw new ArgumentNullException(nameof(push));
    }

    /// <summary>The underlying Push builder owning host options and service registrations.</summary>
    public SchemataPushBuilder Push { get; }

    /// <summary>Host Schemata options shared with the Push builder.</summary>
    public SchemataOptions Schemata => Push.Schemata;

    /// <summary>Service collection receiving Standard Webhooks registrations.</summary>
    public IServiceCollection Services => Push.Services;

    /// <summary>Installs the symmetric <c>v1</c> HMAC-SHA256 signing capability.</summary>
    public StandardWebhooksBuilder UseSymmetricSigning() {
        AddFeature<SymmetricSigningFeature>();
        return this;
    }

    /// <summary>Installs the asymmetric <c>v2a</c> pure Ed25519 signing capability.</summary>
    public StandardWebhooksBuilder UseAsymmetricSigning() {
        AddFeature<AsymmetricSigningFeature>();
        return this;
    }

    /// <summary>Enables active overlap-key rotation (up to 4 keys per attempt).</summary>
    public StandardWebhooksBuilder UseRotation() {
        AddFeature<RotationFeature>();
        return this;
    }

    /// <summary>Projects business JSON to the recommended Standard Webhooks envelope at delivery.</summary>
    public StandardWebhooksBuilder UseRecommendedJson() {
        AddFeature<RecommendedJsonFeature>();
        return this;
    }

    /// <summary>Enables WEV endpoint verification and enforces verified endpoint permission on business delivery.</summary>
    public StandardWebhooksBuilder UseEndpointVerification() {
        AddFeature<EndpointVerificationFeature>();
        return this;
    }

    /// <summary>
    ///     Enables optional scheduled WEV re-verification independently of
    ///     <see cref="UseEndpointVerification" />. Does not enable verification implicitly.
    /// </summary>
    public StandardWebhooksBuilder UsePeriodicVerification(PushVerificationPolicy policy) {
        ArgumentNullException.ThrowIfNull(policy);
        policy.Validate();
        Schemata.Set(PeriodicVerificationFeature.PolicyKey, policy);
        AddFeature<PeriodicVerificationFeature>();
        return this;
    }

    internal void AddFeature<T>()
        where T : ISimpleFeature {
        Push.AddFeature<T>();
    }
}
