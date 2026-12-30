namespace Schemata.Event.Foundation.Runtime;

/// <summary>
///     Tracks whether a broker-backed <see cref="IEventTransport" /> has received durable publish
///     confirmation for the current publication.
/// </summary>
public sealed class EventPublishConfirmation
{
    /// <summary>Whether the broker has confirmed durable acceptance of the published message.</summary>
    public bool IsConfirmed { get; private set; }

    /// <summary>Records durable confirmation from the broker.</summary>
    public void Confirm() {
        IsConfirmed = true;
    }
}
