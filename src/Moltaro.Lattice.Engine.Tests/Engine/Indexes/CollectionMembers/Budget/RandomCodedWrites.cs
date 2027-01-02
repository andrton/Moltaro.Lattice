using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Budget;

// Random writes of Coded, from a seed, in a small arena that fillers keep full. A delete of one entity waits in the store while
// others are written behind it: some find room that the delete did not, and some are withdrawn before they are published.
internal sealed class RandomCodedWrites : IAsyncDisposable
{
    private const int Region = Arena.MaxBlockSize;

    private const int EntitiesAtFirst = 90;

    private static readonly ArenaOptions Options = new()
    {
        SegmentSize = Region,
        MemoryLimit = 32L * 1024 * 1024,
        NativeCapacityLimit = 14L * Region,
        ReservedSegments = 0,
    };

    private readonly ControlledProvider _store = new();

    private readonly List<long> _ids = [];

    private readonly Random _random;

    private long _nextId = 1;

    private long _nextFiller = 1;

    private RandomCodedWrites(int seed)
    {
        _random = new Random(seed);
        Database = EngineDatabase.Create(_store.Options(CodedSchema.Schema), new EngineTestInputs { Arena = Options, DisableBackgroundMaintenance = true });
    }

    public EngineDatabase Database { get; }

    // The deletes that took held blocks.
    public int TookHeldBlocks { get; private set; }

    // The writes behind a delete that were published after it.
    public int PublishedBehind { get; private set; }

    public bool HasEntities => _ids.Count > 0;

    private ILatticeSet Coded => Database.Set("Coded");

    public static async Task<RandomCodedWrites> OpenAsync(int seed)
    {
        var writes = new RandomCodedWrites(seed);
        await writes.Database.OpenAsync().AsTask().WaitAsync(Bound);

        // The first has more members than any that follows, so that the blocks held for a delete stay as many.
        for (var entity = 0; entity < EntitiesAtFirst; entity++)
        {
            await writes.InsertAsync(entity == 0 ? 50 : writes._random.Next(1, 15));
        }

        await writes.FillAsync();

        return writes;
    }

    public ValueTask DisposeAsync() => Database.DisposeAsync();

    // The blocks held for one delete that are not there, once what was retired is freed.
    public int MissingHeldBlocks()
    {
        Database.DrainRetired();

        return Missing();
    }

    // One step; what it did.
    public async Task<string> StepAsync()
    {
        string step;

        if (_random.Next(4) == 0)
        {
            await InsertAsync(_random.Next(1, 30));
            step = "an insert";
        }
        else
        {
            step = await DeleteWithWritesBehindAsync();
        }

        if (_random.Next(2) == 0)
        {
            await FillAsync();
            step += " and a fill";
        }

        return step;
    }

    public async Task DeleteOneAsync() =>
        Assert.True((await Coded.DeleteAsync(TakeId()).AsTask().WaitAsync(Bound)).Changed);

    private async Task<string> DeleteWithWritesBehindAsync()
    {
        var room = await TakeRoomAsync();
        using var commit = new HeldEngineCallback();
        _store.Committing = _ => commit.HoldAsync();

        var deleted = TakeId();
        var delete = Coded.DeleteAsync(deleted).AsTask();
        await commit.ReachedAsync(delete);
        _store.Committing = null;
        TookHeldBlocks += Missing() > 0 ? 1 : 0;

        room.ForEach(Database.Parts!.Arena.Free);

        using var cancellation = new CancellationTokenSource();
        var behind = Enumerable.Range(0, _random.Next(4)).Select(_ => WriteBehind(cancellation.Token)).ToList();

        if (_random.Next(2) == 0)
        {
            await cancellation.CancelAsync();
        }

        commit.Release();
        Assert.True((await delete.WaitAsync(Bound)).Changed);

        foreach (var (write, id, isDelete) in behind)
        {
            await EndAsync(write, id, isDelete);
        }

        return $"the delete of {deleted} with {behind.Count} writes behind it";
    }

    // Blocks of a node that only the writes behind the delete are to find, which the caller frees once it has taken its own.
    private async Task<List<ArenaAddress>> TakeRoomAsync()
    {
        var room = new List<ArenaAddress>();

        if (_random.Next(3) == 0)
        {
            return room;
        }

        for (var fillers = _random.Next(1, 6); fillers > 0; fillers--)
        {
            await Database.Set("Filler").DeleteAsync(_random.NextInt64(1, _nextFiller)).AsTask().WaitAsync(Bound);
        }

        Database.DrainRetired();

        while (Database.Parts!.Arena.TryAllocatePrepared(IndexSchema.NodeBytes - BlockHeader.Size, BlockKindEnum.IndexNode, default, out var node))
        {
            room.Add(node);
        }

        return room;
    }

    private (Task Write, long Id, bool IsDelete) WriteBehind(CancellationToken cancellation)
    {
        var token = _random.Next(3) == 0 ? cancellation : default;

        if (_random.Next(3) == 0)
        {
            var deleted = TakeId();

            return (Coded.DeleteAsync(deleted, token).AsTask(), deleted, true);
        }

        var inserted = _nextId++;

        return (Coded.InsertAsync(RecordOf(inserted, _random.Next(1, 25)), token).AsTask(), inserted, false);
    }

    // The end of a write behind a delete: published, withdrawn, or refused for memory, which a delete of one entity never is.
    private async Task EndAsync(Task write, long id, bool isDelete)
    {
        var failure = await Record.ExceptionAsync(() => write.WaitAsync(Bound));

        if (failure is null)
        {
            PublishedBehind++;
        }
        else if (failure is not OperationCanceledException)
        {
            ExpectRefused(failure);
            Assert.False(isDelete, $"The delete of {id} was refused: {failure}");
        }

        if (Coded.Get(id) is not null)
        {
            _ids.Add(id);
        }
    }

    private async Task InsertAsync(int members)
    {
        var id = _nextId++;
        var failure = await Record.ExceptionAsync(() => Coded.InsertAsync(RecordOf(id, members)).AsTask().WaitAsync(Bound));

        if (failure is null)
        {
            _ids.Add(id);
        }
        else
        {
            ExpectRefused(failure);
        }
    }

    private async Task FillAsync() =>
        _nextFiller += await FullArena.FillUntilRefusedAsync(Database, _nextFiller, FullArena.TagLength, fewerThan: 1_000);

    private LatticeRecord RecordOf(long id, int members)
    {
        var from = _random.Next(4_000);
        var codes = Enumerable.Range(0, members).Select(member => (long)from + (member * _random.Next(1, 4)));
        var words = Enumerable.Range(0, _random.Next(members)).Select(member => $"w{(from + (member * 7)) % 900}");

        return CodedSchema.RecordOf(Database, id, codes, words);
    }

    private long TakeId()
    {
        var place = _random.Next(_ids.Count);
        var id = _ids[place];
        _ids.RemoveAt(place);

        return id;
    }

    private int Missing()
    {
        var missing = 0;

        foreach (ref readonly var held in Database.Parts!.Arena.HeldBlocks)
        {
            missing += held.NodeAllocated ? held.Target - held.Count : 0;
        }

        return missing;
    }

    private static void ExpectRefused(Exception failure) =>
        Assert.Equal(LatticeErrorEnum.WriteRejected, Assert.IsType<LatticeException>(failure).Error);
}
