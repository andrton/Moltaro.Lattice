using Moltaro.Lattice.Access.Values;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Access.Sets;

// An index key checked against the index it is used with: a value or a set of values for each of its leading fields, and an
// optional range or beginning of a text on the field after them, the part at the place Count of the key. The key returned
// has every value bound to its field (IndexValue.Bind), at no allocation and no box; only a set, and the values a key keeps
// in an array when one of them is converted or the key has a set, come in new arrays, which belong to the search the key is
// prepared for. A refusal is an ArgumentException for the parameter "key".
internal static class IndexCriteria
{
    // For a search and a condition: the key as Bind returns it.
    public static IndexKey Prepare(LatticeIndex index, in IndexKey key)
    {
        var bound = Bind(index, key);

        if (bound.HasPrefix)
        {
            throw new NotSupportedException($"A search for the beginning of a text, here in index '{index.Name}', is not implemented yet.");
        }

        return bound;
    }

    // Checks that the index can serve the key and brings its values to the field types.
    private static IndexKey Bind(LatticeIndex index, in IndexKey key)
    {
        if (key.IsDefault)
        {
            throw new ArgumentException($"Index '{index.Name}' was given the default of IndexKey, which is no key; IndexKey.All asks for every entry of an index.", nameof(key));
        }

        var parts = index.Parts;

        if (key.Count > parts.Count)
        {
            throw new ArgumentException($"Index '{index.Name}' covers {parts.Count} field(s); the key has {key.Count} values.", nameof(key));
        }

        var value1 = Equal(index, key, 0);
        var value2 = Equal(index, key, 1);
        var value3 = Equal(index, key, 2);
        var value4 = key.Count > IndexKey.MostWithoutArray ? FourthAndFurther(index, key) : Equal(index, key, 3);

        if (key.From is null && key.To is null)
        {
            return new IndexKey(key.Count, value1, value2, value3, value4, null, null, key.HasSet);
        }

        if (key.Count == parts.Count)
        {
            var what = key.HasPrefix ? "the beginning of a text" : "a range";

            throw new ArgumentException($"Index '{index.Name}' has no field left for {what}: the key gives a value to every field.", nameof(key));
        }

        var ranged = parts[key.Count];
        var from = Range(ranged, key.From);
        var to = key.HasPrefix ? from : Range(ranged, key.To);

        return new IndexKey(key.Count, value1, value2, value3, value4, from, to, key.HasSet, key.HasPrefix);
    }

    // Checks as Bind does, and that at most one entity can match: the index is unique and every field of it has a
    // value that is not null, since a unique index lets any number of entities share a key with a null.
    public static IndexKey PrepareUnique(LatticeIndex index, in IndexKey key)
    {
        var bound = Bind(index, key);

        if (!index.IsUnique)
        {
            throw SeveralCouldMatch(index, "the index is not unique");
        }

        if (bound.HasPrefix)
        {
            throw SeveralCouldMatch(index, "the key has only the beginning of a text");
        }

        if (bound.From is not null || bound.To is not null)
        {
            throw SeveralCouldMatch(index, "the key has a range");
        }

        if (bound.HasSet)
        {
            throw SeveralCouldMatch(index, "the key has a set of values");
        }

        for (var place = 0; place < index.Parts.Count; place++)
        {
            if (place >= bound.Count)
            {
                throw SeveralCouldMatch(index, $"the key gives no value to field '{index.Parts[place].ValueName}'");
            }

            if (bound.ValueAt(place).IsNull)
            {
                throw SeveralCouldMatch(index, $"the value of field '{index.Parts[place].ValueName}' is null");
            }
        }

        return bound;
    }

    private static ArgumentException SeveralCouldMatch(LatticeIndex index, string reason) =>
        new($"More than one entity could match the key in index '{index.Name}': {reason}.", "key");

    // The value of the part at the place given bound to its field; the default, no value, for a place
    // after the values of the key.
    private static IndexValue Equal(LatticeIndex index, in IndexKey key, int place)
    {
        if (place >= key.Count)
        {
            return default;
        }

        var part = index.Parts[place];
        var value = key.ValueAt(place);

        // A value with a type is no null and no set.
        if (value.Type != 0)
        {
            return value.Bind(part.Declaration, part.ValueName, nameof(key));
        }

        return value.Several is { } set ? BindSet(index, part, set) : BindOne(index, part, value);
    }

    // The fourth value of a key of more, and those after it, bound to their fields. A key keeps its own array when none of
    // them changes, so that a read by it allocates nothing; nobody writes the array of a key without a set
    // (IndexKey.WithValueAt).
    private static IndexValue FourthAndFurther(LatticeIndex index, in IndexKey key)
    {
        const int first = IndexKey.MostWithoutArray - 1;
        var bound = key.HasSet ? new IndexValue[key.Count - first] : null;

        for (var place = first; place < key.Count; place++)
        {
            var value = Equal(index, key, place);

            if (bound is null && value.Type != key.ValueAt(place).Type)
            {
                bound = new IndexValue[key.Count - first];

                for (var before = first; before < place; before++)
                {
                    bound[before - first] = key.ValueAt(before);
                }
            }

            if (bound is not null)
            {
                bound[place - first] = value;
            }
        }

        return bound is null ? key.FourthOrFurther : IndexValue.OfSeveral(bound);
    }

    private static IndexValue BindSet(LatticeIndex index, LatticeIndexPart part, IndexValue[] set)
    {
        var bound = new IndexValue[set.Length];

        for (var place = 0; place < bound.Length; place++)
        {
            bound[place] = BindOne(index, part, set[place]);
        }

        return IndexValue.OfSeveral(bound);
    }

    private static IndexValue BindOne(LatticeIndex index, LatticeIndexPart part, in IndexValue value)
    {
        // Where a part can be null is its own to say (LatticeIndexPart.CanBeNull); a null that can
        // stand there is bound as a value is, by the type it was given as. A Reference is given as
        // the key of its target.
        if (value.IsNull && !part.CanBeNull)
        {
            throw new ArgumentException($"Index '{index.Name}': field '{part.ValueName}' is never null.", "key");
        }

        return value.Bind(part.Declaration, part.ValueName, "key");
    }

    // A bound of the range bound to the field after the equal ones; a bound always has a value.
    private static IndexBound? Range(LatticeIndexPart part, IndexBound? bound)
    {
        if (bound is not { } given)
        {
            return null;
        }

        if (given.Held.IsNull)
        {
            throw new ArgumentException($"A bound of a range on field '{part.ValueName}' has no value; IndexBound.Inclusive and IndexBound.Exclusive make one.", "key");
        }

        return new IndexBound(given.Held.Bind(part.Declaration, part.ValueName, "key"), given.IsInclusive);
    }
}
