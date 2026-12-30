using System;
using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Dispatch;

public interface IMessageExecutionScopeRunner
{
    ValueTask<T> RunAsync<T>(
        MessageContext? context,
        Func<IServiceProvider, CancellationToken, ValueTask<T>> work,
        CancellationToken ct = default);
}
