using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Dispatch;
using Schemata.Dispatch.Runtime;

namespace Schemata.Event.Tests.Fixtures;

internal sealed class EventDeadlineRunner(IMessageExecutionScopeFactory scopes, CancellationToken deadline) : IMessageExecutionScopeRunner
{
    public ValueTask<T> RunAsync<T>(MessageContext? context,
        Func<IServiceProvider, CancellationToken, ValueTask<T>> work, CancellationToken ct = default) =>
        new MessageExecutionScopeRunner(scopes).RunAsync(context, work, deadline);
}
