using System;
using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Dispatch;

public interface IMessageExecutionScopeFactory
{
    ValueTask<MessageExecutionScope> CreateAsync(MessageContext? context, CancellationToken ct = default);

    /// <summary>
    ///     Uses <paramref name="scope" /> as the authority for scope-owned fields while
    ///     preserving application values from <paramref name="saved" />.
    /// </summary>
    MessageContext BindToCurrentScope(IServiceProvider scope, MessageContext saved);

    /// <summary>
    ///     Reports whether restoring <paramref name="context" /> requires switching out of
    ///     <paramref name="scope" /> into a different execution boundary.
    /// </summary>
    bool RequiresTransition(IServiceProvider scope, MessageContext context) => true;
}

