using System.Collections.Generic;
using Schemata.Abstractions.Advisors;

namespace Schemata.Event.Skeleton.Advisors;

/// <summary>
///     Advisor pipeline that can handle or block an event before it reaches its handlers.
/// </summary>
public interface IEventConsumeAdvisor : IAdvisor<EventContext, IReadOnlyList<EventSubscriptionMatch>>;
