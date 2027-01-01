namespace Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

// The owned value inside an owned member of a Shelf.
internal sealed class ShelfInner<TNullable>
{
    public TNullable Value { get; set; } = default!;
}
