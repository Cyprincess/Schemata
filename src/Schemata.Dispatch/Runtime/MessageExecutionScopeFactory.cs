using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Schemata.Dispatch.Runtime;

public sealed class MessageExecutionScopeFactory(IServiceScopeFactory scopes) : IMessageExecutionScopeFactory
{
    public ValueTask<MessageExecutionScope> CreateAsync(MessageContext? context, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new MessageExecutionScope(scopes.CreateAsyncScope()));
    }

    public MessageContext BindToCurrentScope(IServiceProvider scope, MessageContext saved) => saved;

    public bool RequiresTransition(IServiceProvider scope, MessageContext context) => false;
}

