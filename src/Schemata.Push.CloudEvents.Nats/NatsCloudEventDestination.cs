using System.Collections.Generic;

namespace Schemata.Push.CloudEvents.Nats;

/// <summary>Application connection alias, publish subject and permitted extension names.</summary>
public sealed record NatsCloudEventDestination(string Connection, string Subject, IReadOnlySet<string> AllowedExtensions)
    : CloudEventsDestination(AllowedExtensions)
{
    public override string Binding => CloudEventsConstants.Bindings.Nats;
}
