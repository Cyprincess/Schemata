using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.CloudEvents;

internal sealed class CloudEventsRegistrationValidator(IServiceProvider services) : IPushRegistrationValidator
{
    public void Validate(string key, PushBindingMaterial binding, IReadOnlyDictionary<string, string?>? metadata) {
        if (metadata is null || !metadata.TryGetValue(CloudEventsConstants.RegistrationBinding, out var protocol)
         || string.IsNullOrWhiteSpace(protocol)
         || services.GetKeyedService<IPushRegistrationValidator>((CloudEventsConstants.Provider, protocol)) is not { } validator) {
            throw new InvalidArgumentException(args: new Dictionary<string, string?> { ["field"] = "metadata.cloudevents.binding" });
        }
        foreach (var extension in ReadExtensions(metadata)) {
            if (!CloudEventValidation.IsValidAttributeName(extension)) {
                throw new InvalidArgumentException(args: new Dictionary<string, string?> { ["field"] = "metadata.cloudevents.extensions" });
            }
        }
        validator.Validate(key, binding, metadata);
    }

    internal static IReadOnlySet<string> ReadExtensions(IReadOnlyDictionary<string, string?> metadata) =>
        metadata.TryGetValue(CloudEventsConstants.RegistrationExtensions, out var extensions) && extensions is not null
            ? new HashSet<string>(extensions.Split(','), StringComparer.Ordinal)
            : EmptyExtensions;

    private static readonly IReadOnlySet<string> EmptyExtensions = new HashSet<string>(StringComparer.Ordinal);
}
