using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions;

namespace Schemata.Dispatch;

public static class RequestDispatcherExtensions
{
    /// <summary>Dispatches a command that has no response payload.</summary>
    public static Task SendAsync<TCommand>(this IRequestDispatcher dispatcher,
        TCommand command, CancellationToken ct = default) where TCommand : ICommand
        => dispatcher.SendAsync<TCommand, Unit>(command, ct);
}
