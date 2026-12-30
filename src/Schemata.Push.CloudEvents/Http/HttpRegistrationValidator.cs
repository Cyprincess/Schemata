using System;
using System.Collections.Generic;
using Schemata.Abstractions.Exceptions;
using Schemata.Push.CloudEvents.Http.WebHooks;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.CloudEvents.Http;

internal sealed class HttpRegistrationValidator(bool webHooks = false) : IPushRegistrationValidator
{
    public void Validate(string key, PushBindingMaterial binding, IReadOnlyDictionary<string, string?>? metadata) {
        if (!Uri.TryCreate(binding.Address, UriKind.Absolute, out var address) || !CloudEventsHttpDestination.IsValidAddress(address)) {
            throw Invalid("registration.binding.address");
        }
        if (metadata is null) return;
        foreach (var pair in metadata) {
            if (pair.Key is CloudEventsConstants.RegistrationBinding or CloudEventsConstants.RegistrationExtensions) continue;
            if (pair.Key == CloudEventsConstants.RegistrationMode && pair.Value is "binary" or "structured") continue;
            if (webHooks && pair.Key is CloudEventsWebHookDestination.OriginKey or CloudEventsWebHookDestination.ConsentKey
                or CloudEventsWebHookDestination.RateKey) continue;
            throw Invalid("metadata");
        }

        if (webHooks) {
            try {
                CloudEventsWebHookDestination.FromBinding(binding, metadata, new HashSet<string>(StringComparer.Ordinal));
            } catch (CloudEventFormatException error) {
                throw Invalid(error.Reason == "webhooks.invalid_credentials" ? "registration.binding.credentials" : "metadata");
            }
        }
    }

    private static InvalidArgumentException Invalid(string field) =>
        new(args: new Dictionary<string, string?> { ["field"] = field });
}
