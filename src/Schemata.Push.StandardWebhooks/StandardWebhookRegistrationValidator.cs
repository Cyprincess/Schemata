using System;
using System.Collections.Generic;
using Schemata.Abstractions.Exceptions;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.StandardWebhooks;

internal sealed class StandardWebhookRegistrationValidator : IPushRegistrationValidator
{
    public void Validate(string key, PushBindingMaterial binding, IReadOnlyDictionary<string, string?>? metadata) {
        if (!StandardWebhookRequest.IsValidProtocolId(key)) throw Invalid("provider_key");
        if (metadata is { Count: > 0 }) throw Invalid("metadata");

        Uri.TryCreate(binding.Address, UriKind.Absolute, out var address);
        try {
            StandardWebhookRequest.ValidateAddress(address);
        } catch (StandardWebhookProtocolException) {
            throw Invalid("registration.binding.address");
        }

        try {
            using var keys = ManagedWebhookKeys.Read(binding, Guid.Empty);
        } catch (StandardWebhookProtocolException) {
            throw Invalid("registration.binding.credentials");
        }
    }

    private static InvalidArgumentException Invalid(string field) =>
        new(args: new Dictionary<string, string?> { ["field"] = field });
}
