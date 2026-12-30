using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Dispatch;

/// <summary>Receives a message at its runtime type within a caller-selected message family.</summary>
public interface IMessageVisitor<TBase, TResult>
{
    /// <summary>Runs the typed operation chosen by the visitor.</summary>
    Task<TResult> VisitAsync<T>(T message, CancellationToken ct) where T : TBase;
}
