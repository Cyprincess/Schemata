using System.Collections.Generic;
using Schemata.Dispatch;

namespace Schemata.Flow.Foundation.Commands;

/// <summary>
///     Internal local command that delivers a dynamically matched event to active catches on one
///     process instance within a write transaction, verifying that the current catch elements still
///     belong to the matched projection before advancing.
/// </summary>
/// <param name="ProcessCanonicalName">Canonical name of the target process instance.</param>
/// <param name="EventName">BPMN message or signal name matched by the subscription.</param>
/// <param name="Payload">In-memory event object delivered as the catch payload.</param>
/// <param name="Token">Target token canonical name for a message catch, or <see langword="null" /> for a signal catch.</param>
/// <param name="Elements">Non-empty catch element names projected by the matched subscriptions.</param>
public sealed record DeliverMatchedCatchRequest(
    string               ProcessCanonicalName,
    string               EventName,
    object               Payload,
    string?              Token,
    IReadOnlySet<string> Elements
) : ICommand<SignalDeliveryResult>, IProcessScoped;
