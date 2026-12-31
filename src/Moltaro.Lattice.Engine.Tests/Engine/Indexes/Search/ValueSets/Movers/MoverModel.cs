using Moltaro.Lattice.TestSupport.Indexes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Movers;

// The movers of a database and what is known of them: every write goes through here, on the thread of its caller, and is
// taken into the model once it completed. A search under way is told of each entity that did not keep its indexed values.
internal sealed class MoverModel(EngineDatabase database, Random random)
{
    private const int Ids = 40;

    private static readonly string?[] Tags = [null, "a", "A", "b"];

    private readonly Dictionary<long, MoverState> _states = [];

    private long _version;

    public IReadOnlyDictionary<long, MoverState> States => _states;

    public int Writes { get; private set; }

    // The search under way, and the entities that matched when it began and since, and have kept the values of its index.
    public (MoverSearch Search, HashSet<long> Kept)? Watched { get; private set; }

    public HashSet<long> Watch(MoverSearch search)
    {
        var kept = _states.Values.Where(search.Matches).Select(state => state.Id).ToHashSet();
        Watched = (search, kept);

        return kept;
    }

    // Writes within the build of an entity: now and then that entity first, which then moves while the search is at it.
    public void WriteWithin(Mover built, int most)
    {
        Assert.NotEqual(0, built.Id);

        if (random.Next(3) == 0)
        {
            Write(built.Id);
        }

        WriteSome(most);
    }

    public void WriteSome(int most)
    {
        for (var write = random.Next(most + 1); write > 0; write--)
        {
            Write();
        }
    }

    public void Write() => Write(random.Next(1, Ids + 1));

    private void Write(long id)
    {
        if (!_states.TryGetValue(id, out var state))
        {
            Replace(null, AnyState(id));

            return;
        }

        switch (random.Next(10))
        {
            case 0 or 1 or 2:
                Replace(state, state with { Group = Group(), Version = ++_version });
                break;
            case 3 or 4:
                Replace(state, AnyState(id));
                break;
            case 5:
                Delete(state);
                break;
            case 6:
                // Created again as it was.
                Delete(state);
                Replace(null, state with { Version = ++_version });
                break;
            case 7:
                Replace(state, state with { Version = ++_version });
                break;
            case 8:
                Replace(state, state with { Tag = Tags[random.Next(Tags.Length)], Version = ++_version });
                break;
            default:
                SwapSlots(state);
                break;
        }
    }

    public MoverSearch NextSearch()
    {
        var (index, parts) = random.Next(6) switch
        {
            0 => ("ByGroup", new[] { MoverPartEnum.Group }),
            1 => ("ByGroupTag", [MoverPartEnum.Group, MoverPartEnum.Tag]),
            2 => ("ByGroupTagNumber", [MoverPartEnum.Group, MoverPartEnum.Tag, MoverPartEnum.Number]),
            3 => ("BySlot", [MoverPartEnum.Slot]),
            4 => ("ByTagSlot", [MoverPartEnum.Tag, MoverPartEnum.Slot]),
            _ => ("ByWide", new[] { MoverPartEnum.Group, MoverPartEnum.Tag, MoverPartEnum.Number }),
        };
        var count = random.Next(1, parts.Length + 1);
        var set = random.Next(count);
        var values = Enumerable.Range(0, count).Select(place => place == set ? Set(parts[place]) : [Value(parts[place])]).ToArray();
        var ranged = count < parts.Length && parts[count] == MoverPartEnum.Number && random.Next(2) == 0;

        return new MoverSearch(index, parts, values, set, ranged ? (random.Next(0, 2), random.Next(1, 4)) : null);
    }

    // The same, by one value of each part or by the whole index now and then, with one or two conditions that many entities
    // match, so that many match them all.
    public MoverSearch NextWithConditions()
    {
        var search = NextSearch();

        search = random.Next(4) switch
        {
            0 => new MoverSearch(search.Index, search.Parts, [], null, null),
            1 => new MoverSearch(search.Index, search.Parts, [.. search.Values.Select(values => new[] { values[0] })], null, search.Numbers),
            _ => search,
        };

        return search with { Conditions = [.. Enumerable.Range(0, random.Next(1, 3)).Select(_ => NextCondition())] };
    }

    private MoverSearch NextCondition()
    {
        MoverPartEnum[] three = [MoverPartEnum.Group, MoverPartEnum.Tag, MoverPartEnum.Number];

        return random.Next(6) switch
        {
            0 => new("ByGroup", three[..1], [[.. Set(MoverPartEnum.Group), .. Set(MoverPartEnum.Group)]], 0, null),
            1 => new("ByTagSlot", [MoverPartEnum.Tag, MoverPartEnum.Slot], [Set(MoverPartEnum.Tag)], 0, null),
            2 => new("BySlot", [MoverPartEnum.Slot], [[null]], null, null),
            3 => new("BySlot", [MoverPartEnum.Slot], [], null, null),
            4 => new("ByWide", three, [[Group()]], null, null),
            _ => new("ByGroupTagNumber", three, [[.. Set(MoverPartEnum.Group), .. Set(MoverPartEnum.Group)], [Value(MoverPartEnum.Tag)]], 0, (random.Next(0, 2), 3)),
        };
    }

    private object?[] Set(MoverPartEnum part) => [.. Enumerable.Range(0, random.Next(1, part == MoverPartEnum.Slot ? 9 : 5)).Select(_ => Value(part))];

    private object? Value(MoverPartEnum part) => part switch
    {
        MoverPartEnum.Group => Group(),
        MoverPartEnum.Tag => Tags[random.Next(Tags.Length)],
        MoverPartEnum.Number => Number(),
        _ => Slot(),
    };

    private int? Group() => random.Next(6) is var group and > 0 ? group : null;

    private long? Number() => random.Next(4) is var number and > 0 ? number : null;

    private int? Slot() => random.Next(2) == 0 ? null : random.Next(1, 25);

    private MoverState AnyState(long id) => new(id, Group(), Tags[random.Next(Tags.Length)], Number(), Slot(), ++_version);

    // A slot that another entity has is refused, and nothing changes.
    private void Replace(MoverState? before, MoverState after)
    {
        try
        {
            OwnThread.Wait(before is null ? database.Set<Mover>().InsertAsync(after.ToEntity()) : database.Set<Mover>().ReplaceAsync(after.ToEntity()));
        }
        catch (LatticeException refusal) when (refusal.Error == LatticeErrorEnum.UniqueConstraintViolation)
        {
            return;
        }

        Take(before, after);
    }

    private void Delete(MoverState state)
    {
        OwnThread.Wait(database.Set<Mover>().DeleteAsync(state.Id));
        _states.Remove(state.Id);
        Watched?.Kept.Remove(state.Id);
        Writes++;
    }

    // Two entities exchange their slots in one batch.
    private void SwapSlots(MoverState one)
    {
        var other = _states.Values.ElementAt(random.Next(_states.Count));

        if (other.Id == one.Id)
        {
            return;
        }

        var (first, second) = (one with { Slot = other.Slot, Version = ++_version }, other with { Slot = one.Slot, Version = ++_version });
        using var batch = database.CreateWriteBatch();
        batch.Replace(first.ToEntity());
        batch.Replace(second.ToEntity());

        // The two may have one tag and one slot of another entity between them.
        try
        {
            OwnThread.Wait(batch.CommitAsync());
        }
        catch (LatticeException refusal) when (refusal.Error == LatticeErrorEnum.UniqueConstraintViolation)
        {
            return;
        }

        Take(one, first);
        Take(other, second);
    }

    private void Take(MoverState? before, MoverState after)
    {
        _states[after.Id] = after;
        Writes++;

        if (Watched is { } watched && (before is null || watched.Search.Compare(before, after) != 0 || !watched.Search.Matches(after)))
        {
            watched.Kept.Remove(after.Id);
        }
    }
}
