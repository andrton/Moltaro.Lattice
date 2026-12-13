namespace Moltaro.Lattice.Schema;

// Build the ordered primary key fields once, before the other declarations.
// A reference can then share every part with its target even when it points
// to the entity type that declares it.
// A Map or Set holding a composite reference uses the same declarations for
// equality and hashing. An edited collection may temporarily contain an invalid
// key. Compare it by CLR value until submission reports the invalid content.
internal sealed record ReferenceTarget(string EntityTypeName, int EntityTypeId, IReadOnlyList<LatticeField> PrimaryKey)
    : IEqualityComparer<PrimaryKey>, IEqualityComparer<PrimaryKey?>
{
    public bool Equals(PrimaryKey x, PrimaryKey y)
    {
        if (x.Count != PrimaryKey.Count || y.Count != PrimaryKey.Count)
        {
            return x.Equals(y);
        }

        for (var index = 0; index < PrimaryKey.Count; index++)
        {
            var field = PrimaryKey[index].Declaration;
            if (!x.Part(index).TryFit(field.Type, out var left) || !y.Part(index).TryFit(field.Type, out var right))
            {
                return x.Equals(y);
            }

            var equal = field.TextComparison is { } comparison
                ? comparison.Equals(left.Text, right.Text)
                : left.SameValue(right);
            if (!equal)
            {
                return false;
            }
        }

        return true;
    }

    public int GetHashCode(PrimaryKey value)
    {
        if (value.Count != PrimaryKey.Count)
        {
            return value.GetHashCode();
        }

        var hash = new HashCode();
        for (var index = 0; index < PrimaryKey.Count; index++)
        {
            var field = PrimaryKey[index].Declaration;
            if (!value.Part(index).TryFit(field.Type, out var part))
            {
                return value.GetHashCode();
            }

            if (field.TextComparison is { } comparison)
            {
                hash.Add(part.Text!, comparison);
            }
            else
            {
                part.AddTo(ref hash);
            }
        }

        return hash.ToHashCode();
    }

    bool IEqualityComparer<PrimaryKey?>.Equals(PrimaryKey? x, PrimaryKey? y) =>
        x.HasValue && y.HasValue ? Equals(x.Value, y.Value) : x.HasValue == y.HasValue;

    int IEqualityComparer<PrimaryKey?>.GetHashCode(PrimaryKey? value) =>
        value.HasValue ? GetHashCode(value.Value) : 0;
}
