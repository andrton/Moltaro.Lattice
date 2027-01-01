namespace Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

// An owned member of a ShelfRow. Without an inner value its Inner is null.
internal sealed record ShelfRowLine(object? Value, int Number, bool HasInner, object? Inner);
