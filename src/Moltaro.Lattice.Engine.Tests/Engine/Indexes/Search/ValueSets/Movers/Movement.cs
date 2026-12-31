using System.Collections.Concurrent;
using Moltaro.Lattice.TestSupport.Indexes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Movers;

// The movers of SetsUnderWritersTests and their one writer. The state of a mover follows from its key and its version, but
// for the slots, which are written down before each exchange. A mark says what a position promises.
internal sealed class Movement(EngineDatabase master)
{
    // The keys 1 to Count: the last Slots of them have a slot each, which the later half of them exchange, and of the others
    // the even ones move.
    public const int Count = 160;

    public const int Slots = 24;

    private const int MarkEvery = 16;

    // The versions a write has begun, and those of writes that completed.
    private readonly long[] _begun = new long[Count + 1];

    private readonly long[] _done = new long[Count + 1];

    private readonly ConcurrentDictionary<(long Id, long Version), int> _slots = new();

    private Mark? _mark;

    // What the last mark promises: every node at its position has these versions or later ones.
    public Mark Latest => Volatile.Read(ref _mark)!;

    public static bool Moves(long id) => IsSlotted(id) ? id > Count - (Slots / 2) : id % 2 == 0;

    public static bool IsSlotted(long id) => id > Count - Slots;

    public long Begun(long id) => Volatile.Read(ref _begun[id]);

    public long[] Done() => [.. Enumerable.Range(0, Count + 1).Select(id => Volatile.Read(ref _done[id]))];

    // Whether a write left the mover as it is.
    public bool IsWritten(MoverState state) =>
        state == StateOf(state.Id, state.Version, _slots.TryGetValue((state.Id, state.Version), out var slot) ? slot : null);

    public static IEnumerable<MoverState> Resting() =>
        Enumerable.Range(1, Count).Where(id => !Moves(id)).Select(id => StateOf(id, 0, IsSlotted(id) ? FirstSlot(id) : null));

    public async Task InsertAsync()
    {
        for (var id = 1L; id <= Count; id++)
        {
            int? slot = IsSlotted(id) ? FirstSlot(id) : null;

            if (slot is { } given)
            {
                _slots[(id, 0)] = given;
            }

            await master.Set<Mover>().InsertAsync(StateOf(id, 0, slot).ToEntity());
        }

        _mark = new Mark(master.Position, Done());
    }

    public void Write(int writes)
    {
        var random = new Random(writes);
        var movers = master.Set<Mover>();

        for (var write = 1; write <= writes; write++)
        {
            long id = random.Next(1, Count + 1);

            if (!Moves(id))
            {
                continue;
            }

            if (IsSlotted(id))
            {
                Exchange(id, Count - random.Next(Slots / 2));
            }
            else
            {
                var version = ++_begun[id];

                if (write % 9 == 0)
                {
                    OwnThread.Wait(movers.DeleteAsync(id));
                    OwnThread.Wait(movers.InsertAsync(StateOf(id, version, null).ToEntity()));
                }
                else
                {
                    OwnThread.Wait(movers.ReplaceAsync(StateOf(id, version, null).ToEntity()));
                }

                Volatile.Write(ref _done[id], version);
            }

            if (write % MarkEvery == 0)
            {
                Volatile.Write(ref _mark, new Mark(master.Position, Done()));
            }
        }
    }

    private void Exchange(long one, long other)
    {
        if (one == other)
        {
            return;
        }

        var slots = (One: _slots[(one, _begun[one])], Other: _slots[(other, _begun[other])]);
        _slots[(one, _begun[one] + 1)] = slots.Other;
        _slots[(other, _begun[other] + 1)] = slots.One;
        var (first, second) = (Interlocked.Increment(ref _begun[one]), Interlocked.Increment(ref _begun[other]));

        using var batch = master.CreateWriteBatch();
        batch.Replace(StateOf(one, first, slots.Other).ToEntity());
        batch.Replace(StateOf(other, second, slots.One).ToEntity());
        OwnThread.Wait(batch.CommitAsync());

        Volatile.Write(ref _done[one], first);
        Volatile.Write(ref _done[other], second);
    }

    private static int FirstSlot(long id) => (int)(id - Count + Slots);

    // A mover goes through the groups 1 to 5 and none; the tag and the number go with it.
    private static MoverState StateOf(long id, long version, int? slot)
    {
        var step = id + version;
        var group = (int)(step % 6);
        var tag = (step % 3) switch
        {
            0 => null,
            1 => "a",
            _ => "B",
        };

        return new MoverState(id, group == 0 ? null : group, tag, step % 4, slot, version);
    }

    internal sealed record Mark(LatticePosition Position, long[] Versions);
}
