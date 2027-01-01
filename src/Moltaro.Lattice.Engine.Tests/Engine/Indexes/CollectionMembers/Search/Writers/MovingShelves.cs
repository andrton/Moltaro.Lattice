using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search.Writers;

// The shelves of MembersUnderWritersTests and their one writer. The state of a shelf follows from its id and its version,
// which its row holds: the even ones move some of their members with every write and keep one, the odd ones never change, and
// two more pass one token to and fro, each time in one batch.
internal sealed class MovingShelves(EngineDatabase master)
{
    public const int Count = 120;

    public const long Token = 777_777;

    // One of the two holds the token when its version is even, and the other when it is odd. Their versions go together.
    public const long OneHolder = Count + 1;

    public const long OtherHolder = Count + 2;

    // The versions a write has begun, and those of writes that completed.
    private readonly long[] _begun = new long[Count + 3];

    private readonly long[] _done = new long[Count + 3];

    public static bool Moves(long id) => id > Count || id % 2 == 0;

    // The member a shelf has in every version, which no other shelf has.
    public static long KeptBy(long id) => 10_000 + id;

    public long Begun(long id) => Volatile.Read(ref _begun[id]);

    public long Done(long id) => Volatile.Read(ref _done[id]);

    public static Shelf<long, long?> StateOf(long id, long version)
    {
        if (id > Count)
        {
            var holds = (id == OneHolder) == (version % 2 == 0);

            return new Shelf<long, long?> { Id = id, Row = (int)version, Lines = [new ShelfLine<long?> { Value = id }, new ShelfLine<long?> { Value = holds ? Token : -1 }] };
        }

        var elements = Enumerable.Range(0, 3).Select(member => (long?)(((id * 7) + (version * 3) + (member * 11)) % 50)).ToList();

        // Every fifth version has more members than a packed collection, and every seventh the kept one before the others.
        elements.AddRange(version % 5 == 4 ? Enumerable.Range(100, 40).Select(member => (long?)member) : []);
        elements.Insert(version % 7 == 6 ? 0 : elements.Count, KeptBy(id));

        return new Shelf<long, long?> { Id = id, Row = (int)version, Elements = elements, Members = [(id + version) % 4, 60 + (id % 3)] };
    }

    public async Task InsertAsync()
    {
        for (var id = 1L; id <= OtherHolder; id++)
        {
            await master.Set<Shelf<long, long?>>().InsertAsync(StateOf(id, 0));
        }
    }

    public void Write(int writes)
    {
        var random = new Random(writes);

        for (var write = 1; write <= writes; write++)
        {
            var id = 2L * random.Next(1, (Count / 2) + 1);

            switch (write % 8)
            {
                case 0:
                    WriteTogether(OneHolder, OtherHolder);
                    break;

                case 1:
                    WriteTogether(id, id == Count ? 2 : id + 2);
                    break;

                case 2 or 3:
                    Commit(id, state => UpdateTo(state).CommitAsync());
                    break;

                default:
                    Commit(id, state => master.Set<Shelf<long, long?>>().ReplaceAsync(state));
                    break;
            }
        }
    }

    private void Commit(long id, Func<Shelf<long, long?>, ValueTask<LatticeWriteResult>> write)
    {
        var version = Interlocked.Increment(ref _begun[id]);
        OwnThread.Wait(write(StateOf(id, version)));
        Volatile.Write(ref _done[id], version);
    }

    private void WriteTogether(long one, long other)
    {
        var (first, second) = (Interlocked.Increment(ref _begun[one]), Interlocked.Increment(ref _begun[other]));

        using var batch = master.CreateWriteBatch();
        batch.Replace(StateOf(one, first));
        batch.Replace(StateOf(other, second));
        OwnThread.Wait(batch.CommitAsync());

        Volatile.Write(ref _done[one], first);
        Volatile.Write(ref _done[other], second);
    }

    private LatticeUpdate UpdateTo(Shelf<long, long?> state)
    {
        var update = master.Set("Shelf").CreateUpdate(state.Id);
        update.Assign("Row", state.Row);
        update.Assign("Elements", state.Elements);
        update.Assign("Members", state.Members);

        return update;
    }
}
