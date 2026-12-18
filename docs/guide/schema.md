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
that name and type, or the class is refused with `BindingFailed`. A property with no field
in the schema is neither stored nor checked by the set. A write leaves it out, and an object
a read returns has the value the class's constructor gives it. So a property you add to the
class is kept only once you add its field to the schema. For a durable store that is a
change of the schema, and there is no migration yet ([status](../../README.md#status)): the
next open with the changed schema is refused with `InvalidSchema`.

A [generated view](reading.md#generated-views-for-a-class) is stricter. Built without a
schema file, it projects every property of the class, and a read through it fails with
`BindingFailed` when a property has no field. Mark such a property on the view with
`[LatticeViewField(nameof(User.Note), Ignore = true)]`.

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
value: its part is written as the path of field identities to it, such as `[5, 1]`.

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

See the [unique index sample](../../src/Moltaro.Lattice.Samples/Indexes/UniqueIndexSample.cs).
