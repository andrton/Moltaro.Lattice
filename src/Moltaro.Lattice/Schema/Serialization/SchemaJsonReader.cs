using System.Globalization;
using System.Text.Json;
using Moltaro.Lattice.Schema.Compilation;

namespace Moltaro.Lattice.Schema.Serialization;

// Reads the JSON schema descriptor into drafts, which SchemaBuilder validates.
//
// The descriptor is closed: a property its form does not have is refused, so that a misspelt
// policy is not read as its default. The reader checks the form only: which properties a
// declaration has, which of them are required, and that a value has the JSON kind its
// property takes and fits the type it is read as. Every rule of the model is SchemaBuilder's.
internal static class SchemaJsonReader
{
    private const string Descriptor = "the descriptor";

    // The properties of a declaration: of a field besides its identity and its name, and of
    // the element, the key and the value of a collection. Never changed, so it is shared.
    private static readonly string[] DeclarationProperties =
        ["Type", "Nullable", "Comparison", "StringStorage", "Enum", "OwnedType", "EntityType", "Element", "Key", "Value"];

    // How deep the text of a descriptor is read, counting the root object as 1. The text of a
    // valid schema nests at most SchemaBuilder.MaximumDepth + 4 deep: the root object, the array
    // of entity types or of owned types, one of them and its array of fields come before the
    // declaration of a field, and each level of a declaration is one object deeper; every other
    // part of a descriptor nests less. The text is read to four times the depth of a
    // declaration, so that a declaration too deep by far, up to 124 deep, is still read and
    // refused by the rule of the model with its field named. Text nested deeper than this is no
    // descriptor of a schema and is refused as a whole. The parser's work for each closing
    // bracket grows with the depth, so this bound also keeps the time to read any text linear
    // in its size.
    private const int MaximumTextDepth = 4 * SchemaBuilder.MaximumDepth;

    // Never changed, so it is shared.
    private static readonly JsonDocumentOptions Options = new() { MaxDepth = MaximumTextDepth };

    public static LatticeSchema Read(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, Options);
        }
        catch (JsonException exception) when (NestsDeeperThan(json, MaximumTextDepth))
        {
            throw SchemaBuilder.Invalid($"the JSON descriptor is nested more than {MaximumTextDepth} deep, deeper than any descriptor of a schema can be.", exception);
        }
        catch (JsonException exception)
        {
            throw SchemaBuilder.Invalid("the JSON descriptor cannot be read.", exception);
        }
        catch (ArgumentException exception)
        {
            // The text has a lone surrogate, which no encoding can hold.
            throw SchemaBuilder.Invalid("the JSON descriptor is not well-formed text.", exception);
        }

        using (document)
        {
            var root = document.RootElement;
            CheckText(root);
            CheckProperties(root, Descriptor, "SchemaVersion", "StringEncoding", "Enums", "OwnedTypes", "EntityTypes");

            var version = root.TryGetProperty("SchemaVersion", out var versionElement)
                ? Int32(versionElement, "SchemaVersion", Descriptor)
                : 1;

            var stringEncoding = root.TryGetProperty("StringEncoding", out var encodingElement)
                ? Name<LatticeStringEncodingEnum>(encodingElement, "StringEncoding", Descriptor)
                : LatticeStringEncodingEnum.Utf8;

            List<EnumTypeDraft> enumTypes = root.TryGetProperty("Enums", out var enumElements)
                ? ReadList(enumElements, "Enums", Descriptor, ReadEnumType)
                : [];

            List<OwnedTypeDraft> ownedTypes = root.TryGetProperty("OwnedTypes", out var ownedElements)
                ? ReadList(ownedElements, "OwnedTypes", Descriptor, ReadOwnedType)
                : [];

            var entityTypes = ReadList(Required(root, "EntityTypes", Descriptor), "EntityTypes", Descriptor, ReadEntityType);

            return SchemaBuilder.BuildSchema(version, stringEncoding, enumTypes, ownedTypes, entityTypes);
        }
    }

    private static EnumTypeDraft ReadEnumType(JsonElement element, int position)
    {
        var place = Place(element, "enum type", position, owner: null);
        CheckProperties(element, place, "Id", "Name", "UnderlyingType", "Flags", "Open", "Members");

        var id = Identity(element, place);
        var name = OptionalString(element, "Name", place);

        var underlyingType = element.TryGetProperty("UnderlyingType", out var underlyingTypeElement)
            ? Name<LatticeFieldTypeEnum>(underlyingTypeElement, "UnderlyingType", place)
            : LatticeFieldTypeEnum.Int32;

        var isFlags = OptionalBoolean(element, "Flags", place);
        var isOpen = OptionalBoolean(element, "Open", place);
        var members = ReadList(Required(element, "Members", place), "Members", place, (member, index) => ReadEnumMember(member, index, name));

        return new EnumTypeDraft(id, name, underlyingType, isFlags, isOpen, members);
    }

    private static EnumMemberDraft ReadEnumMember(JsonElement element, int position, string? owner)
    {
        var place = Place(element, "member", position, owner);
        CheckProperties(element, place, "Name", "Value", "Canonical");

        var name = OptionalString(element, "Name", place);
        var value = Integer(Required(element, "Value", place), "Value", place);
        var isCanonical = OptionalBoolean(element, "Canonical", place);

        return new EnumMemberDraft(name, value, isCanonical);
    }

    private static OwnedTypeDraft ReadOwnedType(JsonElement element, int position)
    {
        var place = Place(element, "owned type", position, owner: null);
        CheckProperties(element, place, "Id", "Name", "ClrType", "Fields");

        var id = Identity(element, place);
        var name = OptionalString(element, "Name", place);
        var clrTypeName = OptionalString(element, "ClrType", place);
        var fields = ReadList(Required(element, "Fields", place), "Fields", place, (field, index) => ReadField(field, index, name));

        return new OwnedTypeDraft(id, name, clrTypeName, fields);
    }

    private static EntityTypeDraft ReadEntityType(JsonElement element, int position)
    {
        var place = Place(element, "entity type", position, owner: null);
        CheckProperties(element, place, "Id", "Name", "ClrType", "Fields", "PrimaryKey", "Indexes", "Version");

        var id = Identity(element, place);
        var name = OptionalString(element, "Name", place);
        var clrTypeName = OptionalString(element, "ClrType", place);
        var fields = ReadList(Required(element, "Fields", place), "Fields", place, (field, index) => ReadField(field, index, name));

        var primaryKey = ReadList(Required(element, "PrimaryKey", place), "PrimaryKey", place, (key, _) => Int32(key, "PrimaryKey", place));

        List<IndexDraft> indexes = element.TryGetProperty("Indexes", out var indexElements)
            ? ReadList(indexElements, "Indexes", place, (index, indexPosition) => ReadIndex(index, indexPosition, name))
            : [];

        var version = OptionalString(element, "Version", place);

        return new EntityTypeDraft(id, name, clrTypeName, fields, primaryKey, indexes, version);
    }

    private static FieldDraft ReadField(JsonElement element, int position, string? owner)
    {
        var place = Place(element, "field", position, owner);
        CheckProperties(element, place, ["Id", "Name", .. DeclarationProperties]);

        var id = Identity(element, place);
        var name = OptionalString(element, "Name", place);

        return new FieldDraft(id, name, ReadDeclaration(element, place, field: place, nesting: 1));
    }

    // What a field holds: everything a field declares except its identity and its name. The
    // element, the key and the value of a collection are declarations of their own, with
    // these properties and no identity and no name. How deep a declaration may be is a rule of
    // the model, which SchemaBuilder checks; a declaration nested deeper than that is refused
    // here already, while it is read, with its field named, as the reader of a saved schema
    // does: so the recursion of reading is bounded by the rule and not by the text. Nesting
    // counts only the collections inside one declaration, which is never more than its depth.
    private static ValueDeclarationDraft ReadDeclaration(JsonElement element, string place, string field, int nesting)
    {
        if (nesting > SchemaBuilder.MaximumDepth)
        {
            throw SchemaBuilder.Invalid($"{field} is nested more than {SchemaBuilder.MaximumDepth} deep; a declaration is at most {SchemaBuilder.MaximumDepth} deep, counted through collections and owned types together.");
        }

        var type = Name<LatticeFieldTypeEnum>(Required(element, "Type", place), "Type", place);
        var isNullable = OptionalBoolean(element, "Nullable", place);

        LatticeStringComparisonEnum? comparison = element.TryGetProperty("Comparison", out var comparisonElement)
            ? Name<LatticeStringComparisonEnum>(comparisonElement, "Comparison", place)
            : null;

        LatticeStringStorageEnum? stringStorage = element.TryGetProperty("StringStorage", out var storageElement)
            ? Name<LatticeStringStorageEnum>(storageElement, "StringStorage", place)
            : null;

        var enumTypeName = OptionalString(element, "Enum", place);
        var ownedTypeName = OptionalString(element, "OwnedType", place);
        var entityTypeName = OptionalString(element, "EntityType", place);

        return new ValueDeclarationDraft(
            type,
            isNullable,
            comparison,
            stringStorage,
            enumTypeName,
            ownedTypeName,
            entityTypeName,
            ReadInnerDeclaration(element, "Element", $"the element of {place}", field, nesting + 1),
            ReadInnerDeclaration(element, "Key", $"the key of {place}", field, nesting + 1),
            ReadInnerDeclaration(element, "Value", $"the value of {place}", field, nesting + 1));
    }

    private static ValueDeclarationDraft? ReadInnerDeclaration(JsonElement element, string property, string place, string field, int nesting)
    {
        if (!element.TryGetProperty(property, out var inner))
        {
            return null;
        }

        CheckProperties(inner, place, DeclarationProperties);
        return ReadDeclaration(inner, place, field, nesting);
    }

    private static IndexDraft ReadIndex(JsonElement element, int position, string? owner)
    {
        var place = Place(element, "index", position, owner);
        CheckProperties(element, place, "Id", "Name", "Fields", "Unique");

        var id = Identity(element, place);
        var name = OptionalString(element, "Name", place);
        var parts = ReadList(Required(element, "Fields", place), "Fields", place, (part, _) => ReadPart(part, place));
        var isUnique = OptionalBoolean(element, "Unique", place);

        return new IndexDraft(id, name, parts, isUnique);
    }

    // A part is one field identity, or a list of steps from a field of the entity type
    // down to the indexed value. One identity is the path of that field alone.
    private static IReadOnlyList<IndexStep> ReadPart(JsonElement part, string place) =>
        part.ValueKind == JsonValueKind.Array
            ? ReadList(part, "Fields", place, (step, _) => ReadStep(step, place))
            : [IndexStep.OfField(Int32(part, "Fields", place))];

    // A step is a field identity, or a word that names the members of the collection before it. Whether
    // the word fits that field is checked with the rest of the path (Compilation.IndexBuilder).
    private static IndexStep ReadStep(JsonElement step, string place) =>
        step.ValueKind != JsonValueKind.String
            ? IndexStep.OfField(Int32(step, "Fields", place))
            : step.GetString() switch
            {
                nameof(CollectionMemberEnum.Element) => IndexStep.OfMember(CollectionMemberEnum.Element),
                nameof(CollectionMemberEnum.Key) => IndexStep.OfMember(CollectionMemberEnum.Key),
                nameof(CollectionMemberEnum.Value) => IndexStep.OfMember(CollectionMemberEnum.Value),
                var word => throw SchemaBuilder.Invalid($"{place} has the step \"{SchemaBuilder.Shown(word)}\" in a path of \"Fields\"; a step is a field identity, or \"Element\", \"Key\" or \"Value\" after the field of a collection."),
            };

    // Names a declaration in a message by its name, with the name of what it belongs to, or
    // by its position when it has no name.
    private static string Place(JsonElement element, string kind, int position, string? owner)
    {
        var name = element.ValueKind == JsonValueKind.Object && element.TryGetProperty("Name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
            ? nameElement.GetString()
            : null;

        if (string.IsNullOrEmpty(name))
        {
            return owner is null ? $"{kind} number {position + 1}" : $"{kind} number {position + 1} of '{SchemaBuilder.Shown(owner)}'";
        }

        return owner is null ? $"{kind} '{SchemaBuilder.Shown(name)}'" : $"{kind} '{SchemaBuilder.Shown(owner)}.{SchemaBuilder.Shown(name)}'";
    }

    // JsonDocument accepts an escaped lone surrogate, such as \ud800, and fails only when the
    // text is taken as a .NET string. Every property name and string is taken here once, so
    // that the rest of the reader works on well-formed text. The walk does not recurse: it holds
    // the enumerator of every object and array it is inside, in an array as deep as the text is
    // read, so it keeps no more than that, however many elements the text has.
    private static void CheckText(JsonElement root)
    {
        var levels = new TextLevel[MaximumTextDepth];
        var depth = 0;

        try
        {
            Take(root);
            while (depth > 0)
            {
                ref var level = ref levels[depth - 1];
                if (level.IsObject ? !level.Properties.MoveNext() : !level.Items.MoveNext())
                {
                    depth--;
                }
                else if (level.IsObject)
                {
                    _ = level.Properties.Current.Name;
                    Take(level.Properties.Current.Value);
                }
                else
                {
                    Take(level.Items.Current);
                }
            }
        }
        catch (InvalidOperationException exception)
        {
            throw SchemaBuilder.Invalid("the JSON descriptor has text that is not well-formed: an escaped surrogate without its pair.", exception);
        }

        // Takes a string as text, and goes into an object or an array.
        void Take(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    levels[depth++] = new TextLevel { IsObject = true, Properties = element.EnumerateObject() };
                    break;

                case JsonValueKind.Array:
                    levels[depth++] = new TextLevel { Items = element.EnumerateArray() };
                    break;

                case JsonValueKind.String:
                    _ = element.GetString();
                    break;
            }
        }
    }

    // Whether the objects and arrays of the text nest deeper than the given depth, the root
    // being 1. It is asked only of text the parser refused, to tell text nested too deep from
    // text that is not JSON. A bracket inside a string does not count, and the scan stops as
    // soon as it knows.
    private static bool NestsDeeperThan(string json, int depth)
    {
        var nesting = 0;
        var inString = false;
        var escaped = false;

        foreach (var character in json)
        {
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (character == '\\')
                {
                    escaped = true;
                }
                else if (character == '"')
                {
                    inString = false;
                }
            }
            else if (character == '"')
            {
                inString = true;
            }
            else if (character is '{' or '[')
            {
                nesting++;
                if (nesting > depth)
                {
                    return true;
                }
            }
            else if (character is '}' or ']')
            {
                nesting--;
            }
        }

        return false;
    }

    // One object or array the walk of CheckText is inside, with the enumerator of what it holds.
    // The enumerators are fields, so that they move on where they are stored.
    private struct TextLevel
    {
        public bool IsObject;
        public JsonElement.ObjectEnumerator Properties;
        public JsonElement.ArrayEnumerator Items;
    }

    // The declaration is an object with properties of its form only, each at most once: of a
    // property given twice, one value would be taken without a word about the other.
    private static void CheckProperties(JsonElement element, string place, params ReadOnlySpan<string> properties)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw SchemaBuilder.Invalid($"{place} is not a JSON object.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!properties.Contains(property.Name))
            {
                throw SchemaBuilder.Invalid($"{place} has the unknown property '{SchemaBuilder.Shown(property.Name)}'.");
            }

            if (!seen.Add(property.Name))
            {
                throw SchemaBuilder.Invalid($"{place} has the property '{SchemaBuilder.Shown(property.Name)}' twice.");
            }
        }
    }

    private static JsonElement Required(JsonElement element, string property, string place) =>
        element.TryGetProperty(property, out var value)
            ? value
            : throw SchemaBuilder.Invalid($"{place} has no {property}.");

    // A missing identity is refused here; a zero, a negative or a repeated one by SchemaBuilder.
    private static int Identity(JsonElement element, string place) =>
        Int32(Required(element, "Id", place), "Id", place);

    private static int Int32(JsonElement value, string property, string place) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : throw SchemaBuilder.Invalid($"the {property} of {place} is not an integer that an int can hold.");

    // The value of an enum member, read exactly from its text, so that every value of the
    // eight integer types is held without rounding and a value outside their range is seen as
    // such.
    private static Int128 Integer(JsonElement value, string property, string place)
    {
        var text = value.ValueKind == JsonValueKind.Number ? value.GetRawText() : null;
        if (text is not null && Int128.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
        {
            return number;
        }

        // A JSON number of digits alone, with no fraction and no exponent, is an integer: one
        // that is beyond Int128 is beyond every integer type an enum type can have.
        var isInteger = text is not null && text.TrimStart('-').All(char.IsAsciiDigit);
        throw SchemaBuilder.Invalid(isInteger
            ? $"{place} has the {property} {SchemaBuilder.Shown(text)}, outside the range of every integer type."
            : $"the {property} of {place} is not an integer.");
    }

    private static string? OptionalString(JsonElement element, string property, string place)
    {
        if (!element.TryGetProperty(property, out var value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : throw SchemaBuilder.Invalid($"the {property} of {place} is not a string.");
    }

    private static bool OptionalBoolean(JsonElement element, string property, string place)
    {
        if (!element.TryGetProperty(property, out var value))
        {
            return false;
        }

        return value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : throw SchemaBuilder.Invalid($"the {property} of {place} is not true or false.");
    }

    // One of the names of a public enum of the schema model, spelt exactly as the member.
    private static TEnum Name<TEnum>(JsonElement value, string property, string place)
        where TEnum : struct, Enum
    {
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        // TryParse also accepts numbers and lists of names; only a single name, spelt as the
        // member, is a name of the descriptor.
        if (text is null || !Enum.TryParse<TEnum>(text, out var parsed) || !Enum.IsDefined(parsed) || parsed.ToString() != text)
        {
            throw SchemaBuilder.Invalid($"{place} has the unknown {property} {SchemaBuilder.Shown(value.GetRawText())}.");
        }

        return parsed;
    }

    private static List<T> ReadList<T>(JsonElement value, string property, string place, Func<JsonElement, int, T> read)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw SchemaBuilder.Invalid($"the {property} of {place} is not an array.");
        }

        var items = new List<T>(value.GetArrayLength());
        foreach (var item in value.EnumerateArray())
        {
            items.Add(read(item, items.Count));
        }

        return items;
    }
}
