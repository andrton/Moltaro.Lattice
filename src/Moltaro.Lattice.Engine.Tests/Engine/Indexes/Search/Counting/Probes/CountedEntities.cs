using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.Counting.Probes;

// The entities of the probes of a count and their writers, each of which has entities and codes of its own. Most of them move on
// to the next place and the next words, which is ahead of a count, so that one counted twice is not made up for by one missed. Of
// each entity the last states are kept, so that a reader can tell every one that a count may have met.
internal sealed class CountedEntities
{
    public const int Writers = 3;

    private const int Kept = 64;

    private readonly EngineDatabase _master;

    private readonly ILatticeSet _set;

    private readonly CountedState?[][] _states;

    private readonly int[] _begun;

    private readonly int[] _done;

    // Of each writer, the ids whose entities hold its codes, and the codes that nobody holds.
    private readonly int[][] _holders;

    private readonly Queue<string>[] _free;

    private int _writes;

    public CountedEntities(EngineDatabase master, int ofEachWriter)
    {
        _master = master;
        _set = master.Set(CountedSchema.EntityType);
        Count = Writers * ofEachWriter;
        _begun = new int[Count];
        _done = new int[Count];
        _states = [.. Enumerable.Range(0, Count).Select(_ => new CountedState?[Kept])];
        _free = [.. Enumerable.Range(0, Writers).Select(_ => new Queue<string>())];
        _holders = [.. Enumerable.Range(0, Writers).Select(writer => Enumerable.Range(0, Math.Max(3, ofEachWriter / 6)).Select(number => writer + (Writers * number)).ToArray())];
        Codes = [.. _holders.SelectMany((ids, writer) => ids.Select((_, number) => CountedSchema.CodeOf(writer, number)))];

        for (var id = 0; id < Count; id++)
        {
            var number = Array.IndexOf(_holders[id % Writers], id);
            var words = id % 5 == 0 ? 0 : id % 7 == 0 ? 12 : 1 + (id % 3);

            _states[id][0] = new CountedState(id, 0, isThere: true, spelling: id, id % CountedSchema.Places.Length,
                number < 0 ? null : CountedSchema.CodeOf(id % Writers, number), [.. Enumerable.Range(0, words).Select(word => (id + (word * 7)) % CountedSchema.Words.Length)]);
        }
    }

    // The ids are 0 to Count less one.
    public int Count { get; }

    public string[] Codes { get; }

    public int Written => Volatile.Read(ref _writes);

    public int[] Begun() => [.. Enumerable.Range(0, Count).Select(id => Volatile.Read(ref _begun[id]))];

    public int[] Done() => [.. Enumerable.Range(0, Count).Select(id => Volatile.Read(ref _done[id]))];

    // Null for a state that is no longer kept.
    public CountedState? StateOf(int id, int version) => Volatile.Read(ref _states[id][version % Kept]) is { } state && state.Version == version ? state : null;

    public async Task InsertAsync(Func<LatticePosition, Task> afterEach)
    {
        foreach (var ids in Enumerable.Range(0, Count).Chunk(20))
        {
            using var batch = _master.CreateWriteBatch();

            foreach (var id in ids)
            {
                batch.Insert(_states[id][0]!.ToRecord(_set.EntityType));
            }

            await afterEach((await batch.CommitAsync().AsTask().WaitAsync(TestWait.Bound)).Position);
        }
    }

    // One step of the writer, 0 to Writers less one.
    public void Write(int writer, Random random)
    {
        switch (random.Next(20))
        {
            case < 9:
                Commit([NextOf(Any())], random);
                break;

            case < 13:
                // Deleted and created again at once, or the other way round.
                var again = Any();
                Commit([NextOf(again, isThere: !Last(again).IsThere)], random);
                Commit([NextOf(again, isThere: !Last(again).IsThere)], random);
                break;

            case < 16:
                int[] several = [.. Enumerable.Range(0, random.Next(2, 7)).Select(_ => Any()).Distinct()];
                Commit([.. several.Select(id => NextOf(id, isThere: !Last(id).IsThere || random.Next(4) != 0))], random);
                break;

            default:
                GiveACode(writer, random);
                break;
        }

        int Any() => writer + (Writers * random.Next(Count / Writers));
    }

    // In one batch two entities exchange their codes, or one goes and leaves its code to the other.
    private void GiveACode(int writer, Random random)
    {
        var (first, second) = (Holder(), Holder());

        if (first == second || !Last(first).IsThere || !Last(second).IsThere)
        {
            // It comes back with a code that is left, if there is one.
            Commit([NextOf(first, isThere: true, code: Last(first).Code ?? (_free[writer].TryDequeue(out var left) ? left : null))], random);

            return;
        }

        var (ofFirst, ofSecond) = (Last(first).Code, Last(second).Code);

        if (random.Next(2) == 0)
        {
            Commit([NextOf(first, isThere: true, ofSecond), NextOf(second, isThere: true, ofFirst)], random);

            return;
        }

        Commit([NextOf(first, isThere: false, code: null), NextOf(second, isThere: true, ofFirst)], random);

        if (ofSecond is not null)
        {
            _free[writer].Enqueue(ofSecond);
        }

        int Holder() => _holders[writer][random.Next(_holders[writer].Length)];
    }

    private CountedState Last(int id) => _states[id][_begun[id] % Kept]!;

    private CountedState NextOf(int id, bool isThere = true) => NextOf(id, isThere, Last(id).Code);

    // Every fourth entity keeps its place, and every second one its first word.
    private CountedState NextOf(int id, bool isThere, string? code)
    {
        var last = Last(id);

        if (!isThere)
        {
            return new CountedState(id, last.Version + 1, isThere, last.Spelling, last.Place, code, last.Words);
        }

        var place = id % 4 == 0 ? last.Place : (last.Place + 1) % CountedSchema.Places.Length;
        int[] words = [.. last.Words.Select((word, number) => id % 2 == 0 && number == 0 ? word : (word + 1) % CountedSchema.Words.Length)];

        return new CountedState(id, last.Version + 1, isThere, last.IsThere ? last.Spelling : last.Spelling + 1, place, code, words);
    }

    private void Commit(CountedState[] next, Random random)
    {
        var wasThere = Array.ConvertAll(next, state => Last(state.Id).IsThere);

        foreach (var state in next)
        {
            Volatile.Write(ref _states[state.Id][state.Version % Kept], state);
            Volatile.Write(ref _begun[state.Id], state.Version);
        }

        using var batch = _master.CreateWriteBatch();

        foreach (var (place, state) in next.Index())
        {
            if (!state.IsThere)
            {
                if (wasThere[place])
                {
                    batch.Delete(CountedSchema.EntityType, CountedSchema.KeyOf(state.Id, random.Next(2)));
                }
            }
            else if (!wasThere[place])
            {
                batch.Insert(state.ToRecord(_set.EntityType));
            }
            else if (random.Next(2) == 0)
            {
                batch.Replace(state.ToRecord(_set.EntityType));
            }
            else
            {
                var update = _set.CreateUpdate(CountedSchema.KeyOf(state.Id, random.Next(2)));
                update.Assign("Version", state.Version);
                update.Assign("Place", CountedSchema.Places[state.Place]);
                update.Assign("Code", state.Code);
                update.Assign("Words", state.SpelledWords());
                batch.Update(update);
            }
        }

        if (batch.Count > 0)
        {
            OwnThread.Wait(batch.CommitAsync());
        }

        foreach (var state in next)
        {
            Volatile.Write(ref _done[state.Id], state.Version);
        }

        Interlocked.Increment(ref _writes);
    }
}
