using System.Collections.Generic;

namespace Schemata.Push.Skeleton.Models;

/// <summary>Input-only transport address and optional credentials or secure references.</summary>
public sealed record PushBindingMaterial(string Address, Dictionary<string, string?>? Credentials = null)
{
    public override string ToString() => nameof(PushBindingMaterial);
}

/// <summary>Input-only registration data for one managed subscription.</summary>
public sealed record PushSubscriptionRegistration(
    PushBindingMaterial Binding,
    string[]? Channels = null,
    string[]? Topics = null);

/// <summary>Provider-specific validation of managed registration material and public metadata.</summary>
public interface IPushRegistrationValidator
{
    /// <summary>Rejects invalid material before the subscription becomes active.</summary>
    void Validate(string key, PushBindingMaterial binding, IReadOnlyDictionary<string, string?>? metadata);
}
