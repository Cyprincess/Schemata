using Schemata.Dispatch;
using Schemata.Push.Skeleton;

namespace Schemata.Push.Foundation.Commands;

/// <summary>
///     Internal execution-side command carrying either an initial or per-target retry delivery plan.
///     Not registered as a remote transport contract.
/// </summary>
public sealed record DeliverPushRequest(
    PushDeliveryPlan Plan,
    string?          Subject = null
) : ICommand<PushReport>;
