# Schema

Every database starts from a schema: the entity types, their fields, primary keys and
indexes, and the enum types. You write it as a JSON descriptor, compile it once and give the
compiled form to the database. The [README](../../README.md#schema) shows a descriptor.

## The descriptor

Entity types, fields, indexes and enum types each have a stable `Id`. A rename keeps the
identity. The descriptor is closed: a property it does not know is an error, not something
to ignore. An entity type may name the .NET class that represents it (`ClrType`); this is
optional.

The class is bound through the fields of its entity type: each field needs a property of
that name and type, or the class is refused with `BindingFailed`. The schema is the only
source of what is stored, and a write of the whole object must never drop a value quietly.
So each public property with a setter (`set` or `init`, private ones included) needs a field
of its name or the mark `[LatticeNotStored]` of `Moltaro.Lattice.Access`. Otherwise the class
is refused with `BindingFailed`, and the message names every such property. The same holds
for the class of an owned type.

```csharp
public sealed class User
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string? Department { get; set; }

    [LatticeNotStored]
    public bool IsSelected { get; set; }   // the application's own state, never stored
}
```

The database never reads or writes a marked property. In an object a read returns, a marked
property has the value the class's constructor gives it. A get-only property needs no mark.
A mark on a property that has a field is refused with `BindingFailed`. To store a new
property, add its field to the schema and remove the mark. For a durable store that is a
[change of the schema](#changing-the-schema-of-a-durable-store).

A [generated view](reading.md#generated-views-for-a-class) built without a schema file has
no member for a marked property, and the view needs no mark of its own for it. A view built
from a schema file has a member for each field the file declares. If the file declares a field
for a marked property and the database's schema does not, the first view checks its fields
and is refused with `BindingFailed`.

Text has three settings:

- `Comparison` on a String field: `Ordinal` or `OrdinalIgnoreCase`.
- `StringStorage` on a String field: `Plain` or `Dictionary`.
- `StringEncoding` on the schema: `Utf8` or `Utf16`.

A `Dictionary` field keeps each distinct text once for the whole database. It pays for a
field with few distinct values. It costs memory and write
time for identifiers, names and other mostly distinct text, which stay `Plain`
([the measured figures](../decisions/strings.md#q04.3-where-should-identical-strings-share-storage)).

## Nested values

A field may hold more than one value:

- An owned type (`OwnedTypes`) is a group of fields that an entity holds as one nested value.
- A `List` preserves order and duplicates. A `Map` rejects duplicate keys. A `Set` keeps the
  first representation of equal members. The schema decides equality for Maps and Sets,
  including lookups in the copies a read returns.
- A `Reference` holds the key of another entity. The target is not checked; a reference
  keeps the identity even when its target is absent.

An owned type does not contain itself, and a declaration nests at most 32 deep, counted
through collections and owned types together. An index may cover a field inside an owned
value: its part is written as the path of field identities to it, such as `[5, 1]`. An index may also
cover [the members of a collection](#indexes-over-the-members-of-a-collection).

Without a .NET class such an entity is a `LatticeRecord` that holds `LatticeOwnedValue`s and
collections. A record copies what is set into it. See the
[nested values sample](../../src/Moltaro.Lattice.Samples/Schema/NestedValuesSample.cs).

An entity's fixed part, including owned fields, must fit in one block, and a collection
entry record in one chunk; with its 32-byte header the fixed part must fit in 65,536 bytes.
Otherwise opening fails with `InvalidSchema` naming the entity type.

## Compiled form and fingerprints

```csharp
// At build or deployment time
var compiled = LatticeSchema.Compile(File.ReadAllText("directory.schema.json"));
compiled.Save("directory.schema.bin");          // or Save(stream)

// At startup
var schema = LatticeSchema.Load("directory.schema.bin");   // or Load(stream)
```

`schema.Fingerprint` is the same for the same declarations on every platform. It changes
with anything that decides how data is laid out, compared or kept unique, and not with a
rename. Each entity type also has a `LayoutFingerprint`, which covers only how its entities
are stored.

The saved form ends with a digest of itself: a file changed in any byte is refused when it is
loaded. A compiled schema saved by an older format is refused with `InvalidSchema`;
regenerate it from the JSON descriptor.

## Changing the schema of a durable store

A durable store keeps the schema it was created with, and there is no migration yet
([status](../../README.md#status)). An open with any other schema is refused with
`InvalidSchema`, also when you only added an index or renamed a field. So declare the indexes
you will need before you create the store.

## Keys with several fields

List the field IDs in the order you will pass their values: `"PrimaryKey": [3, 1]` means
field 3 comes first in every lookup. Each key field must be required, distinct and
immutable, and be a Guid, a String or a signed or unsigned integer of 8, 16, 32 or 64 bits.

With one field, pass its value directly. With several, use `PrimaryKey.Create` for both
records and classes; a class declares the individual fields as properties. Pass the key to
`Get`, `TryView`, `CreateUpdate` or `DeleteAsync`. A wrong count, a null part or a value that
does not fit is an argument error.

```csharp
var tenant = Guid.Parse("36ff6bb7-b032-49d5-9366-06e87d900fbb");
var item = Guid.Parse("ab500801-91d1-4536-b5fa-38733d7daa21");
var ids = PrimaryKey.Create(tenant, item);                               // Guid, Guid
var labels = PrimaryKey.Create(tenant.ToString("D"), item.ToString("D")); // String, String
```

A Guid uses 16 bytes; a "D" string takes 36 bytes in UTF-8 or 72 in UTF-16. Each String part
follows its field's comparison. An integer argument may have a different width if the value
fits, so `PrimaryKey.Create(1, "a")` and `PrimaryKey.Create(1L, "a")` find the same entity.
In ordinary .NET code, though, `PrimaryKey.Equals` uses exact types and ordinal text, and a
`HashSet<PrimaryKey>` keeps both. Use the declared integer types and a consistent text form
when you build keys for your own collections.

Use `Get<T>(index)` with the exact type to read a part, and `LatticeEntityType.PrimaryKey`
for the ordered declarations. A reference to such an entity holds the whole key and counts
as one field in an index search. In a class use `PrimaryKey` for a required reference and
`PrimaryKey?` for an optional one; in a record an absent reference is null. See the
[order sample](../../src/Moltaro.Lattice.Samples/Basics/CompositeKeySample.cs).

## Versions

An entity type may name one of its fields as its version. A replace of a stale copy then
fails instead of undoing someone else's change; [writes and their
outcomes](writes-and-outcomes.md#versions) says what the database does with it. Here the
`User` of the README gets one:

```json
{
  "Id": 1,
  "Name": "User",
  "ClrType": "MyApp.User",
  "Fields": [
    { "Id": 1, "Name": "Id", "Type": "Int64" },
    { "Id": 2, "Name": "Name", "Type": "String" },
    { "Id": 3, "Name": "Department", "Type": "String", "Nullable": true },
    { "Id": 4, "Name": "ConcurrencyStamp", "Type": "String", "Nullable": true }
  ],
  "PrimaryKey": [1],
  "Version": "ConcurrencyStamp"
}
```

The class gets a property for it: `public string? ConcurrencyStamp { get; set; }`.

- The version is a top-level field of type `String` or `Int64`, nullable or not. It is not a
  key field, not in any index and not inside an owned value. Anything else is refused when
  the schema compiles. Choose `String` unless you need a number; [writes and their
  outcomes](writes-and-outcomes.md#versions) states the bounds of an `Int64` version.
- The database owns the value and does not store it: a write needs none, and every read
  computes the version from the state it reads.
- The declaration is part of `schema.Fingerprint` but not of the `LayoutFingerprint`, since
  it changes nothing that is stored.

## Open enums

By default a plain enum accepts its declared codes, and a Flags enum accepts combinations of
its declared bits. Another code fails a write with `ValidationFailed`; using it in an index
search throws `ArgumentException`.

If another system can send a new code before your application knows its name, set
`"Open": true` on the enum declaration. Any value in the backing integer's range then works,
including unknown bits in Flags. Include a default case when you switch on an open enum.
Indexes order codes numerically. A bound .NET enum still has to match the schema's declared
names, values, backing type and Flags setting. `LatticeEnumType.IsOpen` says which rule the
schema uses.

## Indexes over the members of a collection

An index can find an entity by what is in one of its Lists, Sets or Maps: a product by any of its barcodes. In the path of an
index part, the field of the collection is followed by the word that declares what you mean:

| The collection | The word | Finds the entity by |
| --- | --- | --- |
| List or Set | `"Element"` | Each element |
| Map | `"Key"` | Each key |
| Map | `"Value"` | Each value |

This is the whole descriptor of a catalog:

```json
{
  "OwnedTypes": [
    {
      "Id": 1, "Name": "Characteristic",
      "Fields": [
        { "Id": 1, "Name": "Feature", "Type": "Int32" },
        { "Id": 2, "Name": "Number", "Type": "Decimal", "Nullable": true },
        { "Id": 3, "Name": "Text", "Type": "String", "Nullable": true }
      ]
    }
  ],
  "EntityTypes": [
    {
      "Id": 1, "Name": "Product",
      "Fields": [
        { "Id": 1, "Name": "Id", "Type": "Int64" },
        { "Id": 2, "Name": "Kind", "Type": "String" },
        { "Id": 3, "Name": "Name", "Type": "String" },
        { "Id": 4, "Name": "Barcodes", "Type": "Set", "Element": { "Type": "String" } },
        { "Id": 5, "Name": "Words", "Type": "Set", "Element": { "Type": "String", "Comparison": "OrdinalIgnoreCase" } },
        { "Id": 6, "Name": "Characteristics", "Type": "List", "Element": { "Type": "Owned", "OwnedType": "Characteristic" } },
        { "Id": 7, "Name": "Prices", "Type": "Map", "Key": { "Type": "String" }, "Value": { "Type": "Decimal" } }
      ],
      "PrimaryKey": [1],
      "Indexes": [
        { "Id": 1, "Name": "ByBarcode", "Fields": [[4, "Element"]] },
        { "Id": 2, "Name": "ByWord", "Fields": [[5, "Element"]] },
        { "Id": 3, "Name": "ByKindAndNumber", "Fields": [2, [6, "Element", 1], [6, "Element", 2]] },
        { "Id": 4, "Name": "ByText", "Fields": [[6, "Element", 1], [6, "Element", 3]] },
        { "Id": 5, "Name": "ByPrice", "Fields": [[7, "Key"], [7, "Value"]] }
      ]
    }
  ]
}
```

- The `Fields` of an index are its parts in their order. A part that goes into a collection is a list itself:
  `[4, "Element"]` is the field 4, `Barcodes`, and then each of its elements.
- After `"Element"` or `"Value"` the path goes on into an owned type: `[6, "Element", 1]` is the field 1 of a
  characteristic, `Feature`.
- A characteristic has a number or a text, so both are `Nullable`.
- The `Comparison` of the members stands inside `Element`: `Words` ignores case.
- Fields of the entity may stand beside those of a member, in any place.
- All parts that go into a collection have to go into the same one. A path goes into one collection, not into a List inside a List.
- Such an index cannot be `Unique`.
- A schema that breaks one of these rules is refused with `InvalidSchema`, which names the index.

[How to search by such an index, and what it costs](reading.md#one-of-several-values-an-entity-has). The
[catalog sample](../../src/Moltaro.Lattice.Samples/Indexes/CatalogSample.cs) runs this schema with a class. To add such
an index to a durable store later is a [change of its schema](#changing-the-schema-of-a-durable-store).

## Unique indexes

Several entities can have the same indexed values unless the index says otherwise. An index
over several fields compares them together, so the same login may belong to one account in
each tenant:

```json
"Indexes": [
  { "Id": 1, "Name": "ByEmail", "Fields": [5], "Unique": true },
  { "Id": 2, "Name": "ByTenantAndLogin", "Fields": [6, 7], "Unique": true }
]
```

The master refuses a write that would give a value a second owner, whichever node submits
it, and writes nothing. `UniqueConstraintViolation` reports the index name, the complete
`AttemptedKey` as the write spelled it and, for a batch, the operation index. It does not
disclose the current owner's key.

- A value in which any field is missing is not compared: any number of accounts may have no
  email.
- Values are compared as the index orders them: text by the comparison of its field.
- Of concurrent writes of one value, at most one succeeds.
- A batch is checked on the state it leaves, so it may exchange two values, or delete an
  entity and give its value to another.
- To read the one entity with a given value, such as the account with an email, use `Get` on the
  index ([reading](reading.md#one-entity-by-a-unique-value)). Do not use it to check that a value is
  free before a write, since another write can take the value in between: write, and handle
  `UniqueConstraintViolation`.

See the [unique index sample](../../src/Moltaro.Lattice.Samples/Indexes/UniqueIndexSample.cs).
