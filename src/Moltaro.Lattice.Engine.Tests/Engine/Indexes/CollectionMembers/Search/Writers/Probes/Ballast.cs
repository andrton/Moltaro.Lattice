using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search.Writers.Probes;

// Values beside the moving entities, of every size that a collection of theirs takes. A fill pushes what is written meanwhile
// into later segments, and when most of the values go, compaction has room in earlier ones for the blocks of the members.
internal sealed class Ballast(EngineDatabase master, Random random)
{
    public const string EntityType = "Ballast";

    private const int Most = 600;

    private const int InABatch = 50;

    private long[] _ids = [];

    private long _next = 1;

    public void Fill()
    {
        var left = _ids;
        _ids = [.. Enumerable.Range(0, Most).Select(_ => _next++)];
        Commit(_ids, (batch, id) => batch.Insert(Of(id)));
        Commit(left, (batch, id) => batch.Delete(EntityType, id));
    }

    // One of twenty stays, so that few regions are free and nearly all have room.
    public void Empty()
    {
        random.Shuffle(_ids);
        Commit(_ids[(Most / 20)..], (batch, id) => batch.Delete(EntityType, id));
        _ids = _ids[..(Most / 20)];
    }

    private void Commit(long[] ids, Action<ILatticeWriteBatch, long> add)
    {
        foreach (var some in ids.Chunk(InABatch))
        {
            using var batch = master.CreateWriteBatch();

            foreach (var id in some)
            {
                add(batch, id);
            }

            OwnThread.Wait(batch.CommitAsync());
        }
    }

    private LatticeRecord Of(long id) => new(master.Set(EntityType).EntityType)
    {
        ["Id"] = id,
        ["Data"] = new byte[(int)(40 * Math.Pow(150, random.NextDouble()))],
    };
}
