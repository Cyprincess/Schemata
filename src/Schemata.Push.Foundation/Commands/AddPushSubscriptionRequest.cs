using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Schemata.Dispatch;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.Foundation.Commands;

/// <summary>
///     Creates or restores a subscription by <c>(owner, provider, providerKey)</c>.
///     An identical managed registration returns the active row; a conflicting managed registration
///     fails with <see cref="Schemata.Abstractions.Exceptions.AlreadyExistsException" />.
///     A repository veto returns null.
/// </summary>
/// <param name="Owner">The owner canonical name.</param>
/// <param name="Provider">The transport provider name.</param>
/// <param name="ProviderKey">The transport-specific endpoint identity.</param>
/// <param name="Metadata">Non-sensitive provider metadata.</param>
/// <param name="Registration">Input-only material and initial memberships for a managed binding.</param>
public sealed record AddPushSubscriptionRequest(
    string                       Owner,
    string                       Provider,
    string                       ProviderKey,
    Dictionary<string, string?>? Metadata = null,
    PushSubscriptionRegistration? Registration = null
) : ICommand<SchemataPushSubscription?>, ISubscriptionScoped, IRequestPrincipal
{
    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; }

    public string SubscriptionKey => $"{Owner}|{Provider}|{ProviderKey}";
}
