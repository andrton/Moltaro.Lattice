using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine;

// For the tests of the engine: what an instance has begun and not ended, in words for the failure of a wait, as each
// of its parts reports it (EngineDatabase.UnderWay).
internal sealed class EngineActivity
{
    private readonly List<string> _underWay = [];

    private readonly List<ulong> _marks = [];

    public IReadOnlyList<string> UnderWay => _underWay;

    // Numbers that only grow: the sequence of the instance and the frames each connection has added and taken. Equal
    // marks in two readings say that no frame passed between them.
    public IReadOnlyList<ulong> Marks => _marks;

    // On a master: the connections its listener runs, one that is ending included.
    public int Connections { get; set; }

    public void AddIf(bool holds, string what)
    {
        if (holds)
        {
            _underWay.Add(what);
        }
    }

    public void Mark(ulong number) => _marks.Add(number);

    public void Mark(FrameConnection connection)
    {
        var (added, taken) = connection.Passed;
        _marks.Add(added);
        _marks.Add(taken);
    }
}
