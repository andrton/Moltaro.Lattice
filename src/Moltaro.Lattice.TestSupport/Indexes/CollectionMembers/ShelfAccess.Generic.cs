using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Indexes.EveryType;

namespace Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

internal sealed class ShelfAccess<TMember, TNullable>(EveryField member) : ShelfAccess(member)
    where TMember : notnull
{
    public override Type Shelf => typeof(Shelf<TMember, TNullable>);

    public override Type Line => typeof(ShelfLine<TNullable>);

    public override Type Inner => typeof(ShelfInner<TNullable>);

    public override Type Box => typeof(ShelfBox<TNullable>);

    public override Task InsertAsync(ILatticeDatabase database, ShelfRow shelf) =>
        database.Set<Shelf<TMember, TNullable>>().InsertAsync(ToEntity(shelf)).AsTask();

    public override Task ReplaceAsync(ILatticeDatabase database, ShelfRow shelf) =>
        database.Set<Shelf<TMember, TNullable>>().ReplaceAsync(ToEntity(shelf)).AsTask();

    public override LatticeRecord ToRecord(LatticeSchema schema, ShelfRow shelf)
    {
        schema.TryGetEntityType("Shelf", out var type);
        schema.TryGetOwnedType("Box", out var box);
        var entity = ToEntity(shelf);

        return new LatticeRecord(type!)
        {
            ["Id"] = shelf.Id,
            ["Row"] = shelf.Row,
            ["Note"] = shelf.Note,
            ["Elements"] = entity.Elements,
            ["Members"] = entity.Members,
            ["Keyed"] = entity.Keyed,
            ["Values"] = entity.Values,
            ["Lines"] = shelf.Lines.Select(line => line is null ? null : ToOwned(schema, line)).ToList(),
            ["Box"] = shelf.Box is null ? null : new LatticeOwnedValue(box!) { ["Lines"] = shelf.Box.ToDictionary(entry => entry.Key, entry => ToOwned(schema, entry.Line)) },
        };
    }

    public override (List<long> Ids, bool HasMore) Find(ILatticeDatabase database, LatticeFindOptions? options, (string Index, IndexKey Key) search,
        IReadOnlyList<(string Index, IndexKey Key)> conditions) =>
        Find(database.Set<Shelf<TMember, TNullable>>().Index, shelf => shelf.Id, options, search, conditions);

    public override int Count(ILatticeDatabase database, (string Index, IndexKey Key) search, IReadOnlyList<(string Index, IndexKey Key)> conditions) =>
        Count(database.Set<Shelf<TMember, TNullable>>().Index, search, conditions);

    private static LatticeOwnedValue ToOwned(LatticeSchema schema, ShelfRowLine line)
    {
        schema.TryGetOwnedType("Line", out var lineType);
        schema.TryGetOwnedType("Inner", out var innerType);

        return new LatticeOwnedValue(lineType!)
        {
            ["Value"] = line.Value,
            ["Number"] = line.Number,
            ["Inner"] = line.HasInner ? new LatticeOwnedValue(innerType!) { ["Value"] = line.Inner } : null,
        };
    }

    private static Shelf<TMember, TNullable> ToEntity(ShelfRow shelf) => new()
    {
        Id = shelf.Id,
        Row = shelf.Row,
        Note = shelf.Note,
        Elements = shelf.Elements is null ? null : [.. shelf.Elements.Select(Held)],
        Members = [.. shelf.Members.Select(Held)],
        Keyed = shelf.Keyed.ToDictionary(entry => (TMember)entry.Key, entry => entry.Number),
        Values = shelf.Values.ToDictionary(entry => entry.Key, entry => Held(entry.Value)),
        Lines = [.. shelf.Lines.Select(line => line is null ? null : ToLine(line))],
        Box = shelf.Box is null ? null : new ShelfBox<TNullable> { Lines = shelf.Box.ToDictionary(entry => entry.Key, entry => ToLine(entry.Line)) },
    };

    private static ShelfLine<TNullable> ToLine(ShelfRowLine line) => new()
    {
        Value = Held(line.Value),
        Number = line.Number,
        Inner = line.HasInner ? new ShelfInner<TNullable> { Value = Held(line.Inner) } : null,
    };

    private static TNullable Held(object? value) => value is null ? default! : (TNullable)value;
}
