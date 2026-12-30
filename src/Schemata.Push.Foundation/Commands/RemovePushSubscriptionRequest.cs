using System;
using Schemata.Abstractions;
using Schemata.Dispatch;

namespace Schemata.Push.Foundation.Commands;

/// <summary>Requests removal of an existing push subscription.</summary>
/// <param name="Owner">The subscription owner.</param>
/// <param name="Reference">The canonical subscription name.</param>
/// <param name="BindingVersion">The expected binding identity version.</param>
/// <param name="Timestamp">The expected mutation revision.</param>
public sealed record RemovePushSubscriptionRequest(
    string Owner,
    string Reference,
    Guid BindingVersion,
    Guid Timestamp
) : ICommand<Unit>, ISubscriptionScoped
{
    public string SubscriptionKey => $"{Owner}|{Reference}";
}
