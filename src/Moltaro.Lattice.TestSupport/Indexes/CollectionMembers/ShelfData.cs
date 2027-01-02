using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Indexes.EveryType;

namespace Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

// What one seed gives: shelves whose members come from the few values of one type, so that many have keys in common, the
// writes that change them, and searches of their indexes.
internal sealed class ShelfData
{
    // How many members a collection has: none, one, a few, and more than a packed one or the first table of a Set holds.
    private static readonly int[] Counts = [0, 1, 1, 2, 3, 5, 9, 40];

    private static readonly string?[] Notes = [null, "", "a", "b"];

    private readonly Random _random;

    private readonly EverySearchMaker _searches;

    private readonly List<ShelfRow> _shelves = [];

    private long _nextId = 1;

    // Without an encoding the seed gives one: UTF-8 when it is even, UTF-16 when it is odd.
    public ShelfData(ShelfAccess access, int seed, int shelves, string? encoding = null)
    {
        _random = new Random(seed);
        _searches = new EverySearchMaker(_random, field => field.Pool);
        Access = access;
        Seed = seed;
        Encoding = encoding ?? (seed % 2 == 0 ? "Utf8" : "Utf16");
        Schema = access.Compile(Encoding);

        for (var shelf = 0; shelf < shelves; shelf++)
        {
            Add();
        }
    }

    public ShelfAccess Access { get; }

    public int Seed { get; }

    public string Encoding { get; }

    public LatticeSchema Schema { get; }

    public IReadOnlyList<ShelfRow> Shelves => _shelves;

    public Random Random => _random;

    public string On(string node) => $"Members of the type {Access.Member}, seed {Seed}, {Encoding}, on the {node}";

    public ShelfRow Add()
    {
        var shelf = NextShelf(_nextId++);
        _shelves.Add(shelf);

        return shelf;
    }

    // This one and the two below leave out the shelves of the ids given: a batch writes an entity once.
    public ShelfRow Remove(IReadOnlySet<long>? besides = null)
    {
        var place = AnyPlace(besides);
        var removed = _shelves[place];
        _shelves.RemoveAt(place);

        return removed;
    }

    // Gives a shelf another state, as a replace does: the same one, one that differs in a field of its own, in the order or the
    // spelling of its members or in one of them, or one that has nothing in common with it.
    public ShelfRow Change(IReadOnlySet<long>? besides = null)
    {
        var place = AnyPlace(besides);
        var changed = Changed(_shelves[place]);
        _shelves[place] = changed;

        return changed;
    }

    // Changes a shelf by one command of a partial update: the shelf as it then is, and the command.
    public (ShelfRow Shelf, Action<LatticeUpdate> Command) Update(IReadOnlySet<long>? besides = null)
    {
        var place = AnyPlace(besides);
        var (shelf, command) = Updated(_shelves[place]);
        _shelves[place] = shelf;

        return (shelf, command);
    }

    // A search by the key of one member of a shelf, so that most have matches.
    public ShelfSearch NextSearch() => NextOf(_shelves[_random.Next(_shelves.Count)]);

    // A search and one to three conditions for it, most of them by members of one shelf, so that many have matches in common.
    public (ShelfSearch Search, IReadOnlyList<ShelfSearch> Conditions) NextWithConditions()
    {
        var shelf = _shelves[_random.Next(_shelves.Count)];
        var search = _random.Next(3) == 0 ? Whole(AnyIndex()) : NextOf(shelf);

        return (search, [.. Enumerable.Range(0, _random.Next(1, 4)).Select(_ => _random.Next(8) == 0 ? Whole(AnyIndex()) : NextOf(shelf))]);
    }

    private int AnyPlace(IReadOnlySet<long>? besides)
    {
        int place;

        do
        {
            place = _random.Next(_shelves.Count);
        }
        while (besides?.Contains(_shelves[place].Id) == true);

        return place;
    }

    private ShelfSearch NextOf(ShelfRow shelf)
    {
        var index = AnyIndex();
        var entries = index.EntriesOf(shelf).ToList();
        var width = index.Index.Fields.Count;

        return entries.Count == 0
            ? Whole(index)
            : new ShelfSearch(index, _searches.Around(index.Index, OneOf(entries).Key, _random.Next(2) == 0 ? width : _random.Next(1, width + 1)));
    }

    private static ShelfSearch Whole(ShelfIndex index) => new(index, EverySearchMaker.Whole(index.Index));

    private ShelfIndex AnyIndex() => OneOf(Access.Indexes);

    private ShelfRow NextShelf(long id) => new(id)
    {
        Row = NextNumber(),
        Note = OneOf(Notes),
        Elements = _random.Next(6) == 0 ? null : Several(NextValue),
        Members = Different(Several(NextValue), value => value),
        Keyed = Different(Several(NextKeyed), entry => entry.Key),
        Values = [.. Several(NextOfValues).DistinctBy(entry => entry.Key)],
        Lines = Several(NextLine),
        Box = _random.Next(4) == 0 ? null : [.. Several(NextOfBox).DistinctBy(entry => entry.Key)],
    };

    private ShelfRow Changed(ShelfRow shelf) => _random.Next(12) switch
    {
        0 => shelf,
        1 => shelf with { Row = NextNumber() },
        2 => shelf with { Note = OneOf(Notes) },
        3 => shelf with { Elements = shelf.Elements is null ? null : Shuffled(shelf.Elements), Lines = Shuffled(shelf.Lines) },
        4 => shelf with { Elements = shelf.Elements?.Select(Respelled).ToArray(), Members = [.. shelf.Members.Select(Respelled)] },
        5 => shelf with { Elements = Changed(shelf.Elements ?? [], NextValue) },
        6 => shelf with { Members = Different(Changed(shelf.Members, NextValue), value => value) },
        7 => shelf with { Keyed = Different(Changed(shelf.Keyed, NextKeyed), entry => entry.Key) },
        8 => shelf with { Values = [.. Changed(shelf.Values, NextOfValues).DistinctBy(entry => entry.Key)] },
        9 => shelf with { Lines = Changed(shelf.Lines, NextLine) },
        10 => shelf with { Box = shelf.Box is null ? [] : [.. Changed(shelf.Box, NextOfBox).DistinctBy(entry => entry.Key)] },
        _ => NextShelf(shelf.Id),
    };

    private (ShelfRow Shelf, Action<LatticeUpdate> Command) Updated(ShelfRow shelf)
    {
        var value = NextValue();
        var place = shelf.Elements is { Length: > 0 } elements ? _random.Next(elements.Length) : -1;

        switch (_random.Next(8))
        {
            case 0:
                var note = OneOf(Notes);
                return (shelf with { Note = note }, update => update.Assign("Note", note));

            case 1 when place >= 0:
                return (shelf with { Elements = [.. shelf.Elements!, value] }, update => update.ListAppend("Elements", value));

            case 2 when place >= 0:
                return (shelf with { Elements = [.. shelf.Elements!.Select((element, at) => at == place ? value : element)] }, update => update.ListReplace("Elements", place, value));

            case 3 when place >= 0:
                return (shelf with { Elements = [.. shelf.Elements!.Where((_, at) => at != place)] }, update => update.ListRemove("Elements", place));

            case 4:
                return (shelf with { Members = Different([.. shelf.Members, value], held => held) }, update => update.SetAdd("Members", value));

            case 5 when shelf.Members.Length > 0:
                var member = OneOf(shelf.Members);
                return (shelf with { Members = [.. shelf.Members.Where(other => !IsSame(other, member))] }, update => update.SetRemove("Members", Respelled(member)));

            case 6 when shelf.Keyed.Length > 0:
                var (key, number) = (OneOf(shelf.Keyed).Key, NextNumber());
                return (shelf with { Keyed = [.. shelf.Keyed.Select(entry => IsSame(entry.Key, key) ? (entry.Key, number) : entry)] }, update => update.MapSet("Keyed", key, number));

            case 7 when shelf.Values.Length > 0:
                var removed = OneOf(shelf.Values).Key;
                return (shelf with { Values = [.. shelf.Values.Where(entry => entry.Key != removed)] }, update => update.MapRemove("Values", removed));

            default:
                var row = NextNumber();
                return (shelf with { Row = row }, update => update.Assign("Row", row));
        }
    }

    private object? NextValue() => _random.Next(8) == 0 ? null : Respelled(OneOf(Access.Member.Pool));

    private int NextNumber() => _random.Next(-1, 2);

    private (object Key, int Number) NextKeyed() => (OneOf(Access.Member.Pool), NextNumber());

    private (int Key, object? Value) NextOfValues() => (_random.Next(100), NextValue());

    private (int Key, ShelfRowLine Line) NextOfBox() => (_random.Next(100), NextOwned());

    private ShelfRowLine? NextLine() => _random.Next(8) == 0 ? null : NextOwned();

    private ShelfRowLine NextOwned()
    {
        var hasInner = _random.Next(3) != 0;

        return new ShelfRowLine(NextValue(), NextNumber(), hasInner, hasInner ? NextValue() : null);
    }

    // The same value, in another spelling where a field holds one: the case of a text, the scale of a Decimal, the offset of a
    // moment, the sign of a zero.
    private object? Respelled(object? value) =>
        value is string or decimal or float or double or DateTimeOffset && _random.Next(3) == 0 && Access.Member.Respell(value, _random) is var other && other.GetType() == value.GetType()
            ? other
            : value;

    private bool IsSame(object? left, object? right) => Access.Member.Compare(left, right) == 0;

    private T OneOf<T>(IReadOnlyList<T> values) => values[_random.Next(values.Count)];

    private T[] Several<T>(Func<T> next) => [.. Enumerable.Range(0, OneOf(Counts)).Select(_ => next())];

    private T[] Shuffled<T>(T[] values)
    {
        var shuffled = values.ToArray();
        _random.Shuffle(shuffled);

        return shuffled;
    }

    // One goes, one is another, or one comes.
    private T[] Changed<T>(T[] values, Func<T> next)
    {
        var changed = values.ToList();
        var place = _random.Next(changed.Count + 1);

        if (place == changed.Count || _random.Next(3) == 0)
        {
            changed.Insert(place, next());
        }
        else if (_random.Next(2) == 0)
        {
            changed[place] = next();
        }
        else
        {
            changed.RemoveAt(place);
        }

        return [.. changed];
    }

    // The first of those with the same member, as a Set holds one alone and a Map one key.
    private T[] Different<T>(T[] values, Func<T, object?> memberOf)
    {
        var different = new List<T>();

        foreach (var value in values)
        {
            if (different.TrueForAll(other => !IsSame(memberOf(other), memberOf(value))))
            {
                different.Add(value);
            }
        }

        return [.. different];
    }
}
