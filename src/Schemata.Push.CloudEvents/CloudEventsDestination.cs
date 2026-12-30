using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Push.Foundation;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.CloudEvents;

/// <summary>Authorized destination for one endpoint version.</summary>
/// <param name="AllowedExtensions">Extension attributes permitted on this destination.</param>
public abstract record CloudEventsDestination(IReadOnlySet<string> AllowedExtensions)
{
    /// <summary>Key of the protocol-specific <see cref="ICloudEventBinding" />.</summary>
    public abstract string Binding { get; }

    /// <summary>Reads the exact eligible subscription for the impending transmission.</summary>
    public Func<CancellationToken, ValueTask<(SchemataPushSubscription? Binding, PushNotSent? Denial)>>? BeforeSend { get; internal init; }

    /// <summary>Optional application signature source for HTTP POST bindings.</summary>
    public IPushHttpSigner? HttpSigner { get; internal init; }
}

/// <summary>Keyed protocol binding for transmitting a single event.</summary>
public interface ICloudEventBinding
{
    /// <summary>Projects the authorized enrollment material into this binding's protocol destination.</summary>
    CloudEventsDestination CreateDestination(PushBindingMaterial material, IReadOnlyDictionary<string, string?> metadata,
                                             IReadOnlySet<string> allowedExtensions);

    /// <summary>Transmits the projected event using the original attempt's delivery deadline.</summary>
    ValueTask<TransportResult> SendAsync(CloudEventsDestination destination, CloudEvent value, PushAttempt attempt, CancellationToken ct = default);
}
