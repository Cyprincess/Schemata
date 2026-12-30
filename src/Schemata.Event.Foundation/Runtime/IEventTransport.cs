using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Dispatch;
using Schemata.Event.Skeleton;

namespace Schemata.Event.Foundation.Runtime;

/// <summary>Delivers a published event after publish-side advisors and publish observers succeed.</summary>
public interface IEventTransport
{
    /// <summary>Delivers <paramref name="context" /> using the restored publication scope.</summary>
    Task PublishAsync(
        EventContext             context,
        MessageContext           message,
        IServiceProvider         services,
        EventPublishConfirmation confirmation,
        CancellationToken        ct = default
    );
}
