using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Access.Values;

// A full root or ordered command body already binds the shapes, nulls and
// declared values. In that same order, bind the integer types a caller
// supplied within each composite reference before its parts were fitted.
internal struct ReferenceWidths
{
    private List<byte>? _widths;

    public static byte[]? OfRoot(LatticeEntityType type, object?[] values)
    {
        if (!type.HoldsCompositeReferences)
        {
            return null;
        }

        var widths = new ReferenceWidths();
        widths.AddFields(type.FieldsByOrdinal, values);
        return widths.ToArray();
    }

    public readonly byte[]? ToArray() => _widths?.ToArray();

    private void AddFields(ReadOnlySpan<LatticeField> fields, object?[] values)
    {
        foreach (var field in fields)
        {
            Add(field.Declaration, values[field.Ordinal]);
        }
    }

    public void Add(LatticeValueDeclaration declaration, object? value)
    {
        if (value is null || !declaration.HoldsCompositeReferences)
        {
            return;
        }

        if (value is PrimaryKey key)
        {
            for (var index = 0; index < key.Count; index++)
            {
                var type = key.Part(index).SuppliedType;
                if (FieldTypes.IsInteger(type))
                {
                    (_widths ??= []).Add((byte)type);
                }
            }
        }
        else if (value is LatticeOwnedValue owned)
        {
            AddFields(owned.OwnedType.FieldsByOrdinal, owned.Values);
        }
        else if (declaration.Map is { } map)
        {
            foreach (var (mapKey, item) in map.Entries(value))
            {
                Add(declaration.Key!, mapKey);
                Add(declaration.Value!, item);
            }
        }
        else
        {
            foreach (var item in declaration.Sequence!.Elements(value))
            {
                Add(declaration.Element!, item);
            }
        }
    }
}
