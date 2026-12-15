using System;
using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Messaging.Skeleton;

public interface IMessageExecutionScopeFactory
{
    ValueTask<MessageExecutionScope> CreateAsync(MessageContext? context, CancellationToken ct = default);

    /// <summary>
    ///     Reports whether restoring <paramref name="context" /> requires switching out of
    ///     <paramref name="scope" /> into a different execution boundary.
    /// </summary>
    bool RequiresTransition(IServiceProvider scope, MessageContext context) => true;
}

