using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Tests;

internal sealed class TwoWriterRendezvous
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _arrivals;

    internal Task ArriveAsync(CancellationToken ct) {
        if (Interlocked.Increment(ref _arrivals) == 2) {
            _ready.SetResult();
        }

        return _ready.Task.WaitAsync(ct);
    }
}
