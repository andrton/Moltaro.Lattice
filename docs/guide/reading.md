# Reading

Every read is answered from the memory of the node you call, master or child, without a
network call. The examples use the `User` and `Setting` types of the
[README](../../README.md#schema).

## Owned copies

`Get`, `TryGet` and `Enumerate` return copies that belong to you. Nothing you hold changes
when the database changes, and editing a copy changes nothing until you write it. A read is
coherent for one entity; several reads are not a snapshot.

`TryGet` also returns the entity's revision. Pass it to `ReplaceAsync`, `DeleteAsync` or a
batch, and the write fails with `RevisionConflict` if the entity changed since you read it.

## Reading in place

When a short, synchronous function only needs a few fields of one entity, a view reads them
in place, from one written state, without a copy. Resolve a field once when you read it
often.

```csharp
if (settings.TryView("ui.theme", static view => view["Priority"].Get<int>(), out var priority))
{
    Console.WriteLine(priority);
}

var valueField = settings.EntityType.GetField("Value");
var theme = await settings.ViewAsync(
    "ui.theme", session, valueField,
    static (view, field) => view[field].GetString());
if (theme.Found)
{
    Console.WriteLine(theme.Result);
}
```

The callback can read scalars, nested fields, collections and the stored bytes of text or
binary values. `GetPart` borrows a read-only span and `GetString` returns an owned string.
For a composite reference check `IsNull`, then use `GetKeyPart(index)` to borrow one part at
a time in primary-key order. `ViewAsync` waits for the session first and advances it to the
position of the answer.

> **Keep view callbacks short and synchronous.** Do not wait, perform I/O or call any
> database from the callback. Calling `Dispose()` on the same database would deadlock,
> because it waits for this reader to finish. For asynchronous work or I/O, use an owned copy
> from `Get` or `GetAsync`.

A write may publish while the view reads the earlier state. An active view delays the reuse
of memory retired meanwhile. Under memory pressure that can delay a write, a child's
progress, new reads once all protection slots are occupied, and closing. See the
[view sample](../../src/Moltaro.Lattice.Samples/Basics/ViewSample.cs).

### Generated views for a class

The optional generator `Moltaro.Lattice.Generators` writes typed views for an entity class.
Its package is not published yet. Until it is, import into your project file the build file
the samples use, from a clone of this repository; it adds the generator as an analyzer of
your build. Your project targets .NET 10, as the repository does.

```xml
<Import Project="..\Moltaro.Lattice\src\Moltaro.Lattice.Generators\UseGenerator.targets" />
```

Then declare a view for the entity class. The compiler generates its properties; a nested
declaration requires partial containing types.

```csharp
if (users.TryView(1L, static (UserView view) => view.Name.GetString(), out var name))
{
    Console.WriteLine(name);
}

[LatticeView(typeof(User))]
public readonly ref partial struct UserView;
```

When the schema is a file, include it as an `AdditionalFiles` item with a `.schema.json`
suffix to check field binding during the build. For a schema built in code, the first view
checks its fields against the database's schema. `LatticeViewField` on the view selects
Binary or List for a `byte[]` property, supplies nullability for a borrowed field, or omits a
property with `Ignore = true`. Nullable owned, List, Map and Set fields use
`LatticeOptionalView<TView>`: check `HasValue` before using `Value`.

## Finding by index

Each index belongs to one entity type. `Setting.BySectionAndName` orders settings by
`Section`, then `Name`. You name the index to search; Lattice never falls back to scanning
every entity.

```csharp
var bySectionAndName = settings.Index("BySectionAndName");
foreach (var row in bySectionAndName.Find(IndexKey.Equal("ui", "theme")))
{
    Console.WriteLine(row["Value"]);
}

// All names in the section from "a" up to, but excluding, "z", last first, 20 per page.
var range = IndexKey.Equal("ui").Range(IndexBound.Inclusive("a"), IndexBound.Exclusive("z"));
var page = await bySectionAndName.FindAsync(range,
    new LatticeFindOptions { Session = session, Reverse = true, Limit = 20 });
```

- `Index(name)` looks the name up and makes a new object on every call. Keep the object it
  returns, as `bySectionAndName` above, and search through it as often as you need.
- `IndexKey.Equal` matches one to four leading fields in index order; on a wider index it
  matches a prefix. Add `Range` on the next field, or use `IndexKey.All.Range` for a range on
  the first field.
- Results follow index order, with missing values last, or its exact reverse. Each matching
  entity comes at most once, even across deletion and re-creation.
- An unpaged search includes every entity that matches and keeps its indexed values
  throughout the search. The result is not a snapshot.
- Pass the field's type or an exact numeric equivalent, such as an `int` for a `Decimal`
  field. A conversion that would round is refused: an integer field rejects `42.0`.

See the [index sample](../../src/Moltaro.Lattice.Samples/Indexes/IndexSample.cs).

## Reading your own writes

A child can lag behind its master. A `LatticeSession` carries "what I have already seen"
from one operation to the next. An operation that takes a session first waits until its node
has caught up, and fails with `SynchronizationTimeout` rather than answer from older data.

```csharp
var session = new LatticeSession();
var ada = new User { Id = 1, Name = "Ada" };

// Written on one node ...
await master.Set<User>().InsertAsync(ada, session);

// ... and read on another: the read waits until that node has the write.
var read = await child.Set<User>().GetAsync(ada.Id, session);
```

- The synchronous reads, `Get`, `TryGet`, `Enumerate` and an index's `Find`, take no session
  and answer from what the node has. `GetAsync` and `EnumerateAsync` require a session;
  `FindAsync` takes one in its options. A result from `GetAsync` carries a position even
  when the key is absent.
- A write through a child completes once the child has applied it, so its next read sees it.
- To wait once and then read as often as you need, call
  `await child.WaitForPositionAsync(session)`.
- The wait is bounded by `SynchronizationTimeout`: the session's value if set, otherwise the
  database's, 10 seconds by default.

Between HTTP requests, carry the position as text: `session.MinPosition!.Value.ToString()`,
and on the next request `new LatticeSession(LatticePosition.Parse(text))`. Keep it in trusted
server-side storage, or protect it against tampering before you send it to the client and
verify that on return. Reject a malformed position (`LatticePosition.TryParse` returns
`false`) instead of starting a fresh session and losing the dependency.
