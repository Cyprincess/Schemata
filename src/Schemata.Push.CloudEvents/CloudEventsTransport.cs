using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Push.Foundation;
using Schemata.Push.Skeleton;

namespace Schemata.Push.CloudEvents;

/// <summary>Projects the current Push delivery and invokes its authorized CloudEvents binding.</summary>
public sealed class CloudEventsTransport(
    TimeProvider clock, IServiceProvider services, CloudEventProjection projection, ISubscriptionTargets subscriptions,
    IDataProtectionProvider protection
) : IPushTransport
{
    private readonly PushBindingProtection _protection = new(protection);

    /// <inheritdoc />
    public async ValueTask<TransportResult> TrySendAsync(PushAttempt attempt, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        var delivery = attempt.Delivery;
        if (!string.Equals(delivery.Endpoint.Provider, CloudEventsConstants.Provider, StringComparison.Ordinal)) {
            return new PushNotSent(TransportStatus.Rejected, "cloudevents.provider_mismatch");
        }
        if (delivery.RemainingAt(clock.GetUtcNow()) <= TimeSpan.Zero) {
            return new PushNotSent(TransportStatus.Expired, CloudEventsConstants.Expired);
        }

        ICloudEventBinding binding;
        CloudEvent value;
        CloudEventsDestination destination;
        try {
            var current = await subscriptions.FindAsync(delivery.Endpoint, delivery.Audience, ct);
            ct.ThrowIfCancellationRequested();
            if (delivery.RemainingAt(clock.GetUtcNow()) <= TimeSpan.Zero) {
                return new PushNotSent(TransportStatus.Expired, CloudEventsConstants.Expired);
            }
            if (current is null) {
                return new PushNotSent(TransportStatus.Revoked, CloudEventsConstants.EndpointUnavailable);
            }
            if (current.Paused) return new PushNotSent(TransportStatus.Skipped, PushConstants.SubscriptionPaused);
            var material = _protection.ReadBinding(current);
            if (material is null || current.Metadata is not { } metadata
             || !metadata.TryGetValue(CloudEventsConstants.RegistrationBinding, out var protocol)
             || string.IsNullOrWhiteSpace(protocol)) {
                return new PushNotSent(TransportStatus.Rejected, "cloudevents.invalid_destination");
            }

            var projected = projection.Project(delivery);
            CloudEventValidation.Validate(projected);
            var allowed = CloudEventsRegistrationValidator.ReadExtensions(metadata);
            value = ProjectAttributes(projected, allowed);
            if (services.GetKeyedService<ICloudEventBinding>(protocol) is not { } installed) {
                return new PushNotSent(TransportStatus.Rejected, "cloudevents.binding_not_configured");
            }

            var protectedBinding = current.ProtectedBinding;
            binding = installed;
            destination = binding.CreateDestination(material, metadata, allowed) with {
                HttpSigner = protocol is CloudEventsConstants.Bindings.Http or CloudEventsConstants.Bindings.HttpWebHooks
                    ? services.GetKeyedService<IPushHttpSigner>(CloudEventsConstants.Provider) : null,
                BeforeSend = async token => {
                    try {
                        var latest = await subscriptions.FindAsync(delivery.Endpoint, delivery.Audience, token);
                        if (latest is null) return (null, new PushNotSent(TransportStatus.Revoked, CloudEventsConstants.EndpointUnavailable));
                        if (latest.Paused) return (null, new PushNotSent(TransportStatus.Skipped, PushConstants.SubscriptionPaused));
                        return protocol == CloudEventsConstants.Bindings.HttpWebHooks || StringComparer.Ordinal.Equals(latest.ProtectedBinding, protectedBinding)
                            ? (latest, null)
                            : (null, new PushNotSent(TransportStatus.Rejected, "cloudevents.binding_rotated"));
                    } catch (Exception) {
                        token.ThrowIfCancellationRequested();
                        return (null, new PushNotSent(TransportStatus.Rejected, PushConstants.TargetCheckFailed));
                    }
                },
            };
        } catch (CloudEventFormatException ex) {
            ct.ThrowIfCancellationRequested();
            return new PushNotSent(TransportStatus.Rejected, ex.Reason);
        } catch (Exception) {
            ct.ThrowIfCancellationRequested();
            return new PushNotSent(TransportStatus.Rejected, "cloudevents.preparation_failed");
        }

        ct.ThrowIfCancellationRequested();
        if (delivery.RemainingAt(clock.GetUtcNow()) <= TimeSpan.Zero) {
            return new PushNotSent(TransportStatus.Expired, CloudEventsConstants.Expired);
        }
        return await binding.SendAsync(destination, value, attempt, ct);
    }

    private static CloudEvent ProjectAttributes(CloudEvent value, IReadOnlySet<string> allowedExtensions) {
        List<CloudAttribute>? kept = null;
        var attributes = value.Attributes;
        for (var i = 0; i < attributes.Count; i++) {
            var attribute = attributes[i];
            if (CloudEventValidation.IsStandardOptionalAttribute(attribute.Name) || allowedExtensions.Contains(attribute.Name)) {
                kept?.Add(attribute);
                continue;
            }
            if (kept is null) {
                kept = new List<CloudAttribute>(attributes.Count - 1);
                for (var j = 0; j < i; j++) {
                    kept.Add(attributes[j]);
                }
            }
        }
        return kept is null ? value : value with { Attributes = kept };
    }
}
