using System.Collections.Concurrent;
using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search.Writers.Probes.MovingSchema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search.Writers.Probes;

// The entities of MembersUnderEveryWriterProbes and their writers, each of which has entities of its own. The state of an
// entity follows from its id and its version, so that a reader can tell every state a search may have met.
internal sealed class MovingEntities(EngineDatabase master)
{
    public const int Most = Steady + Flickering;

    private static readonly int[] TagCounts = [2, 5, 0, 11, 40, 8, 9];

    // The versions a write has begun, and those of writes that completed. An entity that is not there has the version 0 or an
    // even one among those that flicker.
    private readonly int[] _begun = new int[Most + 1];

    private readonly int[] _done = new int[Most + 1];

    private readonly ConcurrentDictionary<(long Id, int Version), MovingEntity?> _states = [];

    private int _writes;

    private int _kept;

    public int Writes => Volatile.Read(ref _writes);

    public int Begun(long id) => Volatile.Read(ref _begun[id]);

    public int Done(long id) => Volatile.Read(ref _done[id]);

    public int[] AllDone() => [.. Enumerable.Range(0, Most + 1).Select(id => Done(id))];

    // Null for a version in which the entity is not there.
    public MovingEntity? StateOf(long id, int version)
    {
        if (_states.TryGetValue((id, version), out var state))
        {
            return state;
        }

        // What was made is made again after a while, so that a long run holds no more.
        if (Interlocked.Increment(ref _kept) % 5_000 == 0)
        {
            _states.Clear();
        }

        return _states[(id, version)] = Make(id, version);
    }

    public async Task InsertAsync(Func<Task> afterEach)
    {
        for (var id = 1L; id <= Steady; id++)
        {
            _begun[id] = _done[id] = 1;
            await Set.InsertAsync(StateOf(id, 1)!.ToRecord(Set));
            await afterEach();
        }
    }

    // One step of a writer, from 1, which has every entity whose id leaves its number as the rest. A wave inserts all of its
    // flickering entities and deletes most of them, so that compaction finds regions that are nearly empty.
    public void Write(int writer, Random random, bool waves)
    {
        switch (random.Next(waves ? 104 : 100))
        {
            case < 25:
                Commit([NextSteady()], ids => Set.ReplaceAsync(Next(ids[0]).ToRecord(Set)));
                break;

            case < 50:
                Commit([NextSteady()], ids => UpdateTo(Next(ids[0])).CommitAsync());
                break;

            case < 68:
                CommitTogether([.. Enumerable.Range(0, random.Next(2, 6)).Select(_ => random.Next(4) == 0 ? NextFlickering() : NextSteady()).Distinct()]);
                break;

            case < 85:
                CommitTogether([writer, writer + WriterCount]);
                break;

            case < 100:
                // Deleted and inserted again at once, or the other way round.
                var id = NextFlickering();
                Commit([id], Flicker);
                Commit([id], Flicker);
                break;

            default:
                long[] flickering = [.. Enumerable.Range(0, Flickering / WriterCount).Select(place => (long)Steady + writer + (WriterCount * place))];

                foreach (var absent in flickering.Where(id => StateOf(id, Begun(id)) is null))
                {
                    Commit([absent], Flicker);
                }

                random.Shuffle(flickering);

                foreach (var present in flickering.Take(flickering.Length * 9 / 10))
                {
                    Commit([present], Flicker);
                }

                break;
        }

        // The first two of a writer hold its token by turns, and are written only together.
        long NextSteady() => writer + (WriterCount * random.NextInt64(2, Steady / WriterCount));

        long NextFlickering() => Steady + writer + (WriterCount * random.NextInt64(Flickering / WriterCount));

        ValueTask<LatticeWriteResult> Flicker(long[] ids) =>
            StateOf(ids[0], Begun(ids[0])) is { } state ? Set.InsertAsync(state.ToRecord(Set)) : DeleteAsync(ids[0]);
    }

    // The entries of every index of a node that has every write are those of the last states.
    public void ExpectEntries(EngineDatabase node, string where)
    {
        var states = Enumerable.Range(1, Most).Select(id => StateOf(id, Done(id))).OfType<MovingEntity>().ToList();

        foreach (var index in MovingSchema.Indexes)
        {
            var expected = states.SelectMany(state => state.KeysIn(index).Select(key => (Key: key, state.Id))).Order(Comparer<(object?[] Key, long Id)>.Create(Compare)).ToList();
            var entries = IndexContents.Of(node, EntityType, index.Index.Name).Entries.Select(entry => (entry.Key, Id: entry.Entity)).Order(Comparer<(object?[] Key, long Id)>.Create(Compare)).ToList();

            for (var place = 0; place < Math.Min(expected.Count, entries.Count); place++)
            {
                Assert.True(Compare(expected[place], entries[place]) == 0, $"{where}: {index.Index} has {Show(entries[place])} at {place}, where the states have {Show(expected[place])}.");
            }

            Assert.True(expected.Count == entries.Count, $"{where}: {index.Index} has {entries.Count} entries, and the states {expected.Count}.");

            int Compare((object?[] Key, long Id) left, (object?[] Key, long Id) right) =>
                index.Index.Model.CompareKeys(left.Key, right.Key) is var order && order != 0 ? order : left.Id.CompareTo(right.Id);
        }

        static string Show((object?[] Key, long Id) entry) => $"({string.Join(", ", entry.Key)}) of {entry.Id}";
    }

    private ILatticeSet Set { get; } = master.Set(EntityType);

    private MovingEntity Next(long id) => StateOf(id, Begun(id))!;

    private async ValueTask<LatticeWriteResult> DeleteAsync(long id)
    {
        var deleted = await Set.DeleteAsync(id);
        Assert.True(deleted.Changed, $"The entity {id} was not there to delete.");

        return deleted;
    }

    private void Commit(long[] ids, Func<long[], ValueTask<LatticeWriteResult>> write)
    {
        foreach (var id in ids)
        {
            Interlocked.Increment(ref _begun[id]);
        }

        OwnThread.Wait(write(ids));

        foreach (var id in ids)
        {
            Volatile.Write(ref _done[id], _begun[id]);
        }

        Interlocked.Increment(ref _writes);
    }

    private void CommitTogether(long[] ids) => Commit(ids, _ =>
    {
        var batch = master.CreateWriteBatch();

        foreach (var id in ids)
        {
            if (StateOf(id, Begun(id)) is not { } state)
            {
                batch.Delete(EntityType, id);
            }
            else if (id > Steady)
            {
                batch.Insert(state.ToRecord(Set));
            }
            else if (state.Version % 3 == 0)
            {
                batch.Update(UpdateTo(state));
            }
            else
            {
                batch.Replace(state.ToRecord(Set));
            }
        }

        return batch.CommitAsync();
    });

    private LatticeUpdate UpdateTo(MovingEntity state)
    {
        var update = Set.CreateUpdate(state.Id);
        update.Assign("Version", state.Version);
        update.Assign("Tags", state.Tags.ToList());
        update.Assign("Codes", state.Codes.ToHashSet());
        update.Assign("Places", state.Places.ToDictionary(place => place.Tag, place => place.Number));

        return update;
    }

    private static MovingEntity? Make(long id, int version)
    {
        if (version == 0 || (id > Steady && version % 2 == 0))
        {
            return null;
        }

        var writer = (int)((id - 1) % WriterCount) + 1;
        var holdsToken = id <= 2 * WriterCount && (id == writer) == (version % 2 == 0);
        var moving = Enumerable.Range(0, TagCounts[(id + version) % TagCounts.Length])
            .Select(member => (((id * 7) + (version * 3L) + (member * 11)) % Tags.Length, member))
            .Select(place => (place.member + version) % 2 == 0 ? Tags[place.Item1] : OtherTags[place.Item1])
            .ToList();
        var tags = moving.ToList();

        // By turns the first member twice, in two spellings, and the kept one at any place, or in one version of eight nowhere.
        if (version % 4 == 1 && tags.Count > 0)
        {
            tags.Add((version % 8 == 1 ? OtherTags : Tags)[((id * 7) + (version * 3L)) % Tags.Length]);
        }

        if ((id + version) % 8 != 0 || id % 2 != 0)
        {
            tags.Insert(version % (tags.Count + 1), KeptBy(id, version));
        }

        if (holdsToken)
        {
            tags.Add(TokenOf(writer));
        }

        HashSet<long> codes = [(id + version) % 4, 60 + (id % 3)];
        var places = moving.Take(version % 6 == 5 ? 30 : 3).Select((tag, place) => (tag, (version + place) % 3)).ToList();
        places.Add((KeptBy(id, version / 2), (int)(id % 5)));

        if (holdsToken)
        {
            codes.Add(CodeOfToken(writer));
            places.Add((TokenOf(writer), 1));
        }

        return new MovingEntity(id, version, [.. tags], [.. codes], [.. places]);
    }
}
