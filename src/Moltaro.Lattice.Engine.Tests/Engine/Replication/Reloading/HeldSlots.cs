using Moltaro.Lattice.Engine.Protection;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// Every slot of the protection of reads of the load a child has now, held until it is disposed: a read that comes meanwhile
// waits for one. The slots are taken as a checkpoint takes them, which a child that is not Ready yet does not refuse.
internal sealed class HeldSlots : IDisposable
{
    private readonly ReadEpochs _epochs;

    private readonly List<int> _slots = [];

    public HeldSlots(EngineDatabase child)
    {
        _epochs = child.Epochs;
        for (var slot = 0; slot < _epochs.SlotCount; slot++)
        {
            _slots.Add(_epochs.EnterForCheckpoint(CancellationToken.None));
        }
    }

    public void Dispose()
    {
        foreach (var slot in _slots)
        {
            _epochs.Exit(slot);
        }

        _slots.Clear();
    }
}
