using Schemata.Dispatch;

namespace Schemata.Event.Skeleton;

/// <summary>
///     Marker interface for event payloads published through
///     <see cref="IEventBus" />.
/// </summary>
public interface IEvent : IMessage;
