using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.Storage.Values;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Entries.Probes;

// One collection of a shelf of GrowingMembersProbes as the numbers of its members, and the writes of one more and one less. A
// List, the values of a Map and the lines hold each value twice, of a text in two spellings; a Set and the keys of a Map once.
internal sealed class GrowingCollection(string name, string type, ShelfAccess access, Random random)
{
    private readonly List<int> _numbers = [];

    private int _next;

    public int Count => _numbers.Count;

    public ShelfRow Shelf => Of(_numbers);

    // The counts at which the collection takes another form: the last of a packed one and of one block, of its records and
    // of the table of a Set or a Map.
    public static int[] BordersOf(LatticeSchema schema, string name)
    {
        Assert.True(schema.TryGetEntityType("Shelf", out var shelf));
        var structure = RootLayout.Compile(shelf, schema).Structure;
        var borders = new List<int> { CollectionLookup.MostCompactEntries };

        for (uint position = 0; structure.RootPath(position) is { } path; position++)
        {
            var field = path[^1].Declaration.Type;

            if (path[0].Name != name || field is not (LatticeFieldTypeEnum.List or LatticeFieldTypeEnum.Set or LatticeFieldTypeEnum.Map))
            {
                continue;
            }

            var record = structure.ElementOf((int)position);
            borders.Add(record.HoldsDescriptors ? record.RecordsPerChunk : ValueBlocks.ChunkPayload / record.Size);

            if (field != LatticeFieldTypeEnum.List)
            {
                borders.Add(Enumerable.Range(1, 100_000).First(count => CollectionLookup.IsChunked(new ValueDescriptor { Length = (uint)count })) - 1);
            }
        }

        return [.. borders.Order()];
    }

    // Members come to any place and go from any place.
    public void ChangeTo(int count)
    {
        while (_numbers.Count < count)
        {
            _numbers.Insert(random.Next(_numbers.Count + 1), _next++);
        }

        while (_numbers.Count > count)
        {
            _numbers.RemoveAt(random.Next(_numbers.Count));
        }
    }

    // Another member comes in the place of one, so that the count says nothing of the change.
    public void ExchangeOne()
    {
        _numbers[random.Next(_numbers.Count)] = _next++;
    }

    public void Add(LatticeSchema schema, LatticeUpdate update)
    {
        var place = random.Next(_numbers.Count + 1);
        var number = _next++;
        _numbers.Insert(place, number);

        switch (name)
        {
            case "Elements":
                update.ListInsert(name, place, TwiceOf(number));
                break;

            case "Members":
                update.SetAdd(name, ValueOf(number, spelling: 0));
                break;

            case "Keyed":
                update.MapSet(name, ValueOf(number, spelling: 0), number % 3);
                break;

            case "Values":
                update.MapSet(name, number, TwiceOf(number));
                break;

            case "Lines":
                update.ListInsert(name, place, access.OwnedLineOf(schema, LineOf(number)));
                break;

            default:
                update.MapSet("Box.Lines", number, access.OwnedLineOf(schema, LineOf(number)));
                break;
        }
    }

    public void Remove(LatticeSchema schema, LatticeUpdate update)
    {
        var place = random.Next(_numbers.Count);
        var number = _numbers[place];
        _numbers.RemoveAt(place);

        switch (name)
        {
            case "Elements" or "Lines":
                update.ListRemove(name, place);
                break;

            case "Members":
                update.SetRemove(name, ValueOf(number, spelling: 1));
                break;

            case "Keyed":
                update.MapRemove(name, ValueOf(number, spelling: 1));
                break;

            case "Values":
                update.MapRemove(name, number);
                break;

            default:
                update.MapRemove("Box.Lines", number);
                break;
        }
    }

    private ShelfRow Of(IReadOnlyList<int> numbers)
    {
        var shelf = new ShelfRow(1) { Row = 1, Elements = [], Note = "note" };

        return name switch
        {
            "Elements" => shelf with { Elements = [.. numbers.Select(TwiceOf)] },
            "Members" => shelf with { Members = [.. numbers.Select(number => ValueOf(number, spelling: 0))] },
            "Keyed" => shelf with { Keyed = [.. numbers.Select(number => (ValueOf(number, spelling: 0), number % 3))] },
            "Values" => shelf with { Values = [.. numbers.Select(number => (number, (object?)TwiceOf(number)))] },
            "Lines" => shelf with { Lines = [.. numbers.Select(LineOf)] },
            _ => shelf with { Box = [.. numbers.Select(number => (number, LineOf(number)))] },
        };
    }

    private ShelfRowLine LineOf(int number) => new(TwiceOf(number), number / 2 % 3, HasInner: number % 5 != 0, number % 5 != 0 ? ValueOf(number, spelling: 0) : null);

    private object TwiceOf(int number) => ValueOf(number / 2, number % 2);

    // Every tenth text is longer than an entry of an index holds itself.
    private object ValueOf(int number, int spelling) => type switch
    {
        "Int64" => (long)number,
        "Decimal" => spelling == 0 ? number : number * 1.00m,
        "Folded" => TextOf(number, spelling),
        "Depot" => PrimaryKey.Create(TextOf(number, spelling), number % 4),
        _ => throw new ArgumentOutOfRangeException(nameof(number), type, "It is no type of the probe."),
    };

    private static string TextOf(int number, int spelling) => $"{number} ".PadRight(number % 10 == 0 ? 100 : 10, spelling == 0 ? 'x' : 'X');
}
