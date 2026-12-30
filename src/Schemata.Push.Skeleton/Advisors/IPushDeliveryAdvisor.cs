using Schemata.Abstractions.Advisors;

namespace Schemata.Push.Skeleton.Advisors;

/// <summary>Filters a target after its binding, content, and deadline are resolved.</summary>
public interface IPushDeliveryAdvisor : IAdvisor<PushDelivery>;
