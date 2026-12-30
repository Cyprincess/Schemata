using System.Collections.Generic;
using System.Linq;
using Schemata.Abstractions.Exceptions;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.CloudEvents.Nats;

internal sealed class NatsRegistrationValidator : IPushRegistrationValidator
{
    public void Validate(string key, PushBindingMaterial binding, IReadOnlyDictionary<string, string?>? metadata) {
        if (!NatsCloudEventBinding.IsValidPublishSubject(binding.Address)) throw Invalid("registration.binding.address");
        if (metadata is null || metadata.Keys.Any(key => key != CloudEventsConstants.RegistrationBinding
                                                      && key != CloudEventsConstants.RegistrationConnection
                                                      && key != CloudEventsConstants.RegistrationExtensions)
         || !metadata.TryGetValue(CloudEventsConstants.RegistrationConnection, out var connection)
         || string.IsNullOrEmpty(connection)
         || connection.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '_' or '-'))) {
            throw Invalid("metadata");
        }
    }

    private static InvalidArgumentException Invalid(string field) =>
        new(args: new Dictionary<string, string?> { ["field"] = field });
}
