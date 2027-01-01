using System.Collections.Concurrent;
using Moltaro.Lattice;

namespace ApplicationTables;

// Where a node learns the position at which the master published a mark. In one process it is a dictionary; between
// processes the node would ask its master over the connection it has.
internal sealed class MarkBoard
{
    private readonly ConcurrentDictionary<long, TaskCompletionSource<LatticePosition>> _marks = new();

    public void Published(long mark, LatticePosition position) => Entry(mark).TrySetResult(position);

    public async Task<LatticePosition> WaitAsync(long mark, TimeSpan timeout)
    {
        var position = await Entry(mark).Task.WaitAsync(timeout);
        _marks.TryRemove(mark, out _);
        return position;
    }

    private TaskCompletionSource<LatticePosition> Entry(long mark) =>
        _marks.GetOrAdd(mark, _ => new TaskCompletionSource<LatticePosition>(TaskCreationOptions.RunContinuationsAsynchronously));
}
