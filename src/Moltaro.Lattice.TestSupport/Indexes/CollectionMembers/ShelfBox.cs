namespace Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

// The owned value of a Shelf that holds a collection and can be absent.
internal sealed class ShelfBox<TNullable>
{
    public Dictionary<int, ShelfLine<TNullable>> Lines { get; set; } = [];
}
