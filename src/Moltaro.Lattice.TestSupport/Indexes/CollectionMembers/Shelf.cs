namespace Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

// An entity that holds values of one type as the members of a collection of every form: of a List and a Set, as the keys and
// as the values of a Map, and inside the owned values of a List and of a Map that is itself inside an owned value. Row and
// Note are fields of its own that stand beside them in a key. TNullable is the type a position without a value holds.
internal sealed class Shelf<TMember, TNullable>
    where TMember : notnull
{
    public long Id { get; set; }

    public int Row { get; set; }

    public string? Note { get; set; }

    public List<TNullable>? Elements { get; set; }

    public HashSet<TNullable> Members { get; set; } = [];

    public Dictionary<TMember, int> Keyed { get; set; } = [];

    public Dictionary<int, TNullable> Values { get; set; } = [];

    public List<ShelfLine<TNullable>?> Lines { get; set; } = [];

    public ShelfBox<TNullable>? Box { get; set; }
}
