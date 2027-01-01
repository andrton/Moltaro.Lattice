namespace Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

// An owned member of a collection of a Shelf: a value, a number and another owned value that can be absent.
internal sealed class ShelfLine<TNullable>
{
    public TNullable Value { get; set; } = default!;

    public int Number { get; set; }

    public ShelfInner<TNullable>? Inner { get; set; }
}
