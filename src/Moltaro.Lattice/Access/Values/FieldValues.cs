using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Access.Values;

// How a value that a caller gives by itself, a field value or a primary key, is checked against
// the schema. Values inside owned values and collections are RecordValues' business; a value of a
// key or a bound to search an index with is IndexValue.Bind's, which takes the check of text from
// here.
internal static class FieldValues
{
    // Returns the value in the field's exact .NET type: a value of that type as it is, and a number of
    // another type as a part of a search key takes it, by the same code (IndexValue.TryConvertTo; the
    // remarks of IndexKey): an integer of another width that fits, any integer for a Decimal, an integer
    // that a Float32 or a Float64 holds exactly, a Float32 for a Float64, and a Float64 for a Float32 when
    // it converts back to itself. So a literal such as 1 works for an Int64 field, for a Decimal field, for
    // an Enum field, which holds the integer of its enum type, and for a Reference, which holds the key of
    // its target. Text that is not well-formed and an integer that an enum type does not allow are the
    // checks of the write. For the types a primary key may have, the integers, String and Guid, the rule is
    // that of a key given as an argument.
    public static object Normalize(LatticeField field, object value, string parameterName) =>
        value.GetType() == field.Declaration.ValueType ? value : Converted(field, value, parameterName);

    // A non-null composite reference for a record or class. A caller setting
    // a record gets a shape error immediately, while malformed text is a write
    // error. Keep the existing immutable value if every width already matches.
    public static object? NormalizeReference(LatticeValueDeclaration declaration, object value, bool writing)
    {
        if (value is not PrimaryKey key || !TryBind(declaration.Target!, key, writing, normalize: true, out var converted))
        {
            return null;
        }

        return converted is null ? value : PrimaryKey.FromOwned(converted);
    }

    // A read borrows the caller's key, including any integers of another width. Only a value
    // retained in its declared types needs a copy when a width changes.
    private static bool TryBind(ReferenceTarget target, in PrimaryKey key, bool checkText, bool normalize, out LatticeKeyPart[]? converted)
    {
        converted = null;
        var fields = target.PrimaryKey;
        if (key.Count != fields.Count)
        {
            return false;
        }

        for (var index = 0; index < fields.Count; index++)
        {
            var part = key.Part(index);
            var field = fields[index].Declaration;
            if (!part.TryFit(field.Type, out var bound))
            {
                return false;
            }

            if (checkText && bound.Text is { } text && !WellFormedText.IsWellFormed(text))
            {
                return false;
            }

            if (normalize && converted is null && !part.SameValue(bound))
            {
                converted = new LatticeKeyPart[fields.Count];
                for (var previous = 0; previous < index; previous++)
                {
                    converted[previous] = key.Part(previous);
                }
            }

            if (converted is not null)
            {
                converted[index] = bound.WithSuppliedType(part.SuppliedType);
            }
        }

        return true;
    }

    public static bool ValidLookup(ReferenceTarget target, in PrimaryKey key) =>
        TryBind(target, key, checkText: true, normalize: false, out _);

    public static void ValidateLookup(LatticeEntityType entityType, in PrimaryKey key)
    {
        if (!ValidLookup(entityType.Target, key))
        {
            throw InvalidKey(entityType);
        }
    }

    public static ArgumentException InvalidKey(LatticeEntityType entityType) =>
        new($"The key must match all {entityType.PrimaryKey.Count} fields of '{entityType.Name}' in primary key order.", "key");

    // A value of another type than that of the field, converted as a part of a search key is, or refused.
    private static object Converted(LatticeField field, object value, string parameterName) =>
        IndexValue.Of(value).TryConvertTo(field.Declaration.ScalarType, out var converted)
            ? converted.ToObject()!
            : throw CannotBeUsed(field, value, parameterName);

    // The refusal of a value, not null, that cannot be used for the field, for the parameter named: of a
    // value given by itself here, and of a value of an index key or a bound (IndexValue.Bind).
    public static ArgumentException CannotBeUsed(LatticeField field, object value, string parameterName) =>
        CannotBeUsed(field.Declaration, field.Name, value, parameterName);

    public static ArgumentException CannotBeUsed(LatticeValueDeclaration declaration, string fieldName, object value, string parameterName) =>
        new($"Field '{fieldName}' is {declaration.Type}; the {value.GetType().Name} value '{value}' cannot be used for it.", parameterName);

    // The key of the values of a whole entity that a save already validated, so every key field has one.
    public static object KeyOfValues(LatticeEntityType entityType, object?[] values) =>
        KeyOfEntity(entityType, values, nameof(values));

    // The key of a whole entity given to a delete, from its values by ordinal, in the form a caller supplies a
    // key: the value of its one key field, or a PrimaryKey of several in key order. A key field without a value
    // is an ArgumentException; the rest is checked as a key given by itself is (NormalizeKey).
    public static object KeyOfEntity(LatticeEntityType entityType, object?[] values, string parameterName)
    {
        var fields = entityType.PrimaryKey;
        if (fields.Count == 1)
        {
            return values[fields[0].Ordinal] ?? throw NoKeyValue(entityType, fields[0], parameterName);
        }

        var parts = new LatticeKeyPart[fields.Count];
        for (var index = 0; index < parts.Length; index++)
        {
            var value = values[fields[index].Ordinal] ?? throw NoKeyValue(entityType, fields[index], parameterName);
            parts[index] = LatticeKeyPart.From(value);
        }

        return PrimaryKey.FromOwned(parts);
    }

    private static ArgumentException NoKeyValue(LatticeEntityType entityType, LatticeField field, string parameterName) =>
        new($"Key field '{entityType.Name}.{field.Name}' has no value; an entity is deleted by its key.", parameterName);

    // A fitting integer is sufficient for lookup. A retry also has to
    // reproduce the type supplied by the caller before normalization.
    public static byte[]? KeyWidths(object supplied)
    {
        if (supplied is PrimaryKey key)
        {
            byte[]? widths = null;
            for (var index = 0; index < key.Count; index++)
            {
                var type = key.Part(index).Type;
                if (FieldTypes.IsInteger(type))
                {
                    widths ??= new byte[key.Count];
                    widths[index] = (byte)type;
                }
            }

            return widths;
        }

        var scalar = IndexValue.Of(supplied).Type;
        return FieldTypes.IsInteger(scalar) ? [(byte)scalar] : null;
    }

    public static object NormalizeKey(LatticeEntityType entityType, object key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (entityType.PrimaryKey.Count == 1)
        {
            return NormalizeArgument(entityType.PrimaryKey[0], key, nameof(key));
        }

        if (key is not PrimaryKey composite || !TryBind(entityType.Target, composite, checkText: true, normalize: true, out var converted))
        {
            throw InvalidKey(entityType);
        }

        return converted is null ? key : PrimaryKey.FromOwned(converted);
    }

    // A value given as an argument to look an entity up with by its primary key. Normalized as
    // above, and text that is not well-formed is refused as a value of another type is, since no
    // stored value can be equal to it, so a lookup by it could only find nothing. A value set into a
    // record is not checked for it; the write checks it.
    public static object NormalizeArgument(LatticeField field, object value, string parameterName)
    {
        var normalized = Normalize(field, value, parameterName);

        if (normalized is string text)
        {
            ThrowIfNotWellFormed(field, text, parameterName);
        }

        return normalized;
    }

    // A String key given as an argument that is not well-formed text: ArgumentException, the
    // message of a value that cannot be used for the field.
    public static void ThrowIfNotWellFormed(LatticeField field, string text, string parameterName) =>
        ThrowIfNotWellFormed(field.Declaration, field.Name, text, parameterName);

    public static void ThrowIfNotWellFormed(LatticeValueDeclaration declaration, string fieldName, string text, string parameterName)
    {
        if (!WellFormedText.IsWellFormed(text))
        {
            throw new ArgumentException(
                $"Field '{fieldName}' is {declaration.Type}; the value '{text}' is not well-formed text, it has a surrogate without its pair, and cannot be used for it.",
                parameterName);
        }
    }
}
