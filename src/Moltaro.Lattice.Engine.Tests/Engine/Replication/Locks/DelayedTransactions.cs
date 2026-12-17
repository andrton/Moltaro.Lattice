using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks;

// Hold whole transactions while grants travel over the same socket.
// Only the relay edits the list. Re-number the stream and recompute each check.
internal sealed class DelayedTransactions
{
    private readonly List<WireFrame> _held = [];
    private volatile bool _released;
    private ulong _sequence;

    public void Release() => _released = true;

    public IEnumerable<WireFrame> Pass(WireFrame frame)
    {
        if (_released)
        {
            foreach (var held in _held)
            {
                yield return held.WithStreamSequence(++_sequence);
            }

            _held.Clear();
        }
        else if (frame.Kind == FrameKindEnum.Transaction)
        {
            _held.Add(frame);
            yield break;
        }

        yield return frame.WithStreamSequence(++_sequence);
    }
}
