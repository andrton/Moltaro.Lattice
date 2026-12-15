# Moltaro.Lattice

A schema-driven in-memory object database for .NET, designed for compact storage,
low-allocation access, master-coordinated writes, PostgreSQL persistence and local
read replicas.

## Quick start

Lattice keeps hot data in memory on a master and optional local read replicas.
Use `MemoryOnly` for data that can disappear when the master closes.
To keep writes across restarts, use the [PostgreSQL provider](#reopen-a-postgresql-database). A child can lag
and does not reconnect automatically. Use a session when a read depends on a write.

From the repository root with the .NET 10 SDK, try the [samples](src/Moltaro.Lattice.Samples):

```sh
cd src
dotnet run --project Moltaro.Lattice.Samples
```

The last sample reports that the Identity stores are still pending. To try one
database in your own .NET 10 console project, reference
`src/Moltaro.Lattice.Engine/Moltaro.Lattice.Engine.csproj` and use this program.
It prints `dark` and closes the database when the program ends.

```csharp
using System;
using Moltaro.Lattice;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

var schema = LatticeSchema.Compile("""
    {
      "SchemaVersion": 1,
      "EntityTypes": [{
        "Id": 1, "Name": "Setting",
        "Fields": [
          { "Id": 1, "Name": "Id", "Type": "String" },
          { "Id": 2, "Name": "Section", "Type": "String" },
          { "Id": 3, "Name": "Value", "Type": "String" }
        ],
        "PrimaryKey": [1],
        "Indexes": [{ "Id": 1, "Name": "BySection", "Fields": [2] }]
      }]
    }
    """);

await using var database = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
{
    PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
    Schema = schema,
});

var settings = database.Set("Setting");
await settings.InsertAsync(new LatticeRecord(settings.EntityType)
{
    ["Id"] = "ui.theme",
    ["Section"] = "ui",
    ["Value"] = "dark",
});

foreach (var setting in settings.Index("BySection").Find(IndexKey.Equal("ui")))
{
    Console.WriteLine(setting["Value"]);
}
```

For a larger example, start with the [schema](#schema) below. See also
[index searches](src/Moltaro.Lattice.Samples/Indexes/IndexSample.cs),
[atomic batches](src/Moltaro.Lattice.Samples/Writes/WriteBatchSample.cs) and
[write outcomes](#write-outcomes).

## Status

The samples and tests run on the native engine. The public contract may still change.

The quick start selects `MemoryOnly` so it runs without a server.
The default for a master is `Durable`. Supply a persistence provider
when using that default or validation fails with `InvalidConfiguration`.

### Reopen a PostgreSQL database

You can give two applications independent databases in the same PostgreSQL
database. Choose a different, dedicated PostgreSQL schema name for each
store. For example, use `inventory` and `orders` with the same connection
string. The name you register in dependency injection is local to your
application. It does not choose the store.

Reference `Moltaro.Lattice.PostgreSql` alongside the engine. With
`using Moltaro.Lattice.PostgreSql;`, the compiled `schema` from the quick
start and a connection string from your configuration, try the following
against a disposable PostgreSQL database.

```csharp
var provider = new LatticePostgreSqlProvider(connectionString, "inventory");
LatticeWriteResult saved;
await using (var first = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
{
    PersistenceProvider = provider,
    Schema = schema
}))
{
    var store = first.Set("Setting");
    saved = await store.UpsertAsync(new LatticeRecord(store.EntityType)
    {
        ["Id"] = "ui.theme",
        ["Section"] = "ui",
        ["Value"] = "dark"
    });
}

await using var reopened = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
{
    PersistenceProvider = provider
});
Console.WriteLine(reopened.Set("Setting").Get("ui.theme")!["Value"]);
Console.WriteLine(reopened.Position == saved.Position);
```

With no intervening writes this prints `dark` and `True`. Before
serving requests the master loads its saved base, replays the journal
written after it and builds the indexes. In the background it saves the
entities that changed into the base and removes the journal behind it,
262,144 positions at a time.
That starts once 64 MiB of journal has been written since the last save
(`CheckpointJournalBytes`) or five seconds after the first change
(`CheckpointAge`). Lower either to shorten a reopen after heavy writes,
at the cost of more writing to PostgreSQL. Stored receipts are not yet
removed when they expire.

On first open let the provider create its own PostgreSQL schema.
The role needs permission to create it. On subsequent opens omit the Lattice schema or supply the
same saved definition. A different definition gives `InvalidSchema`.
A missing store without a definition gives `InvalidConfiguration`.
If the schema already exists but its contents are incomplete, opening
fails with `Unavailable`. Check the selected database and schema before
attempting recovery. Never drop a schema to work around an open error.
If the connection failed during creation, the server may already have
committed the catalog. Restore connectivity and open the same store
with the original schema.

Only one master can hold a store. Stop the old master before starting
its replacement. Use a direct PostgreSQL session. A proxy that pools
transactions cannot preserve the session lock. After a crash, the
server's dead connection detection settings determine how soon it
releases leadership. A second master gets `Unavailable` with the reason.
The default open timeout is 30 seconds, including loading the base and replaying the journal.
Increase `OpenTimeout` when a larger database needs more time to load.
A larger timeout can delay reporting a failed open.

If cancellation or the open deadline interrupts the initial PostgreSQL
connection negotiation, the call can return while the driver still
holds a socket. It closes when negotiation finishes or the driver's
`Timeout` expires (15 seconds by default, zero is refused). This
connection never runs store commands or takes leadership. Rapid
retries can temporarily tie up several sockets. An acquired session
is released before a failed open returns.

A successful write has both a committed PostgreSQL transaction and a
published in-memory result. The master commits each group of writes,
with the receipts of their operation IDs, in one transaction sent in
one round trip.

If PostgreSQL rejects a group, for example because a statement of it
failed, nothing of the group is stored and its writes get `Unavailable`.
The master stays Ready. Send the write again once the cause is fixed.

If the server cannot be reached, or the connection ends while a commit
is under way, the writes wait and reads go on from what was already
published. The master connects again, checks whether the commit arrived,
and then completes each waiting write once. It waits at most
`PersistenceRecoveryTimeout`, 30 seconds by default, counted from the
first failure. If the server is still unreachable by then, a write that
may have committed gets `IndeterminateOutcome`, every other waiting write
gets `Unavailable`, and the master becomes Faulted. Close it and reopen
the same store once the server is back. Use the operation ID of an
`IndeterminateOutcome` to [check the outcome](#write-outcomes) after
reopening. Submitting a new write could apply the change twice. A longer
wait rides out longer outages, and callers wait longer before they learn
of one. A write repeated with `LatticeSession.ForRetry`, or forwarded by
a child, waits for the server in the same way before it checks its
operation ID.

Every `LeadershipCheckInterval`, five seconds by default, the master
checks that it still holds its store, even when nobody writes. If its
PostgreSQL session was ended, for example by an administrator, it takes
the store back, unless another master has taken it in the meantime. In
that case it becomes Faulted and stops answering, and it writes nothing
more. A shorter interval notices sooner, at the cost of one small query
each time. The same check finds a store that lost a commit the master
already acknowledged, as after a failover of PostgreSQL to an
asynchronous standby that had not received it: the master becomes
Faulted at its next write or check and writes nothing more to that store.

A failed background save of the base does not affect writes. It is
tried again after a pause that doubles from 100 ms up to `CheckpointAge`.
`CheckpointFailures` in the [local status](#checking-local-status)
counts the failures in a row.

`PersistenceAttemptTimeout` defaults to five seconds per provider
attempt after opening. A receipt lookup and a commit each have their
own deadline. Increase it for a slow store at the cost of
waiting longer to detect a failure. A lookup that cannot finish in
time returns `Unknown`. See the
[executable sample](https://github.com/andrton/Moltaro.Lattice/blob/main/src/Moltaro.Lattice.Samples/Hosting/PostgreSqlSample.cs).

### Engine features

| Area | Works today | Limits and plans |
| --- | --- | --- |
| Data | Classes and records support all key types, scalar and enum fields, owned values, Lists, Maps, Sets and references. Both text comparisons work in UTF-8 and UTF-16. | An entity's fixed part, including owned fields, must fit in one block and a collection entry record in one chunk. Otherwise opening fails with `InvalidSchema` naming the entity type. |
| Reads | Primary key reads return owned copies. By-name and generated typed views read one state in place. | View callbacks must be short and synchronous. Several reads do not share a snapshot. |
| Indexes | Every node maintains declared indexes, including paths into owned values. Searches support paging in either direction and return each entity at most once. | `IndexKey.Equal` matches up to four leading fields. A range can follow on the next field. |
| Writes | Write whole entities, assign fields or edit collections, individually or in atomic batches. The master enforces unique indexes. Each write has an ID for [lookup and safe repeat](#write-outcomes). | The master retains outcomes for 15 minutes by default. Closing a MemoryOnly master ends recovery. |
| Children | A child loads the whole database over TCP while the master keeps writing, builds local indexes, applies changes at their committed positions and forwards writes. | Children can lag. Use a session for dependent reads. Automatic reconnection is planned. |
| Storage failures | A Durable master rides out an outage of PostgreSQL within the storage recovery wait and completes each waiting write once. A rejected group leaves it Ready. It checks its leadership at an interval and takes back a store no other master took. | A master that cannot recover in time, or whose store another master took, becomes Faulted and has to be reopened. |
| Inspection | [Local status](#checking-local-status) reports lifecycle, connection, progress, memory, queued writes and failed checkpoints. | A child cannot request live master status yet. |
| Memory | Each instance budgets storage, write preparation, publication and active connections. Bounded background work compacts storage, releases empty segments and shrinks collection lookups. | Earlier readers keep their storage until they finish. The master budgets delivery history separately. |

The [engine design reference](docs/design/README.md),
[accepted decisions](docs/decisions/README.md) and
[prototype evidence](docs/design/prototype-evidence.md) are now maintained here.
For milestone planning, start with the [planning handoff](docs/design/planning-handoff.md).

## What it is, and what it is not

Lattice is one database with one master. The master executes every write. A child is a
full copy of the database in its own memory. It applies changes from the master
and can lag behind. It answers local reads without a network call.
See [Status](#status) for what works today.

An application uses a master and a child through the same interface. A write called on
a child is sent to the master, executed there, and its result is returned to the caller.
The calling code is the same on both and does not need to know which it runs on.

Lattice is not a distributed database that accepts a write on any node. There is no
second master, and a child never executes a write by itself. When a child cannot reach
the master, a write it knows could not execute fails with `Unavailable`. If the master
may have received the whole request and the outcome is unknown, the child reports
`IndeterminateOutcome`. Local reads that require no position can continue.
A fair picture is a database with a master and, in every other process,
a read replica that works like a cache which never misses and which the application
never has to invalidate.

## Schema

A JSON descriptor declares the entity types, their fields, primary keys and indexes, and
the enum types. Entity types, fields, indexes and enum types each have a stable identity,
which a rename keeps. A String field may say how it is compared (`Comparison`: `Ordinal`
or `OrdinalIgnoreCase`) and stored (`StringStorage`: `Plain` or `Dictionary`), and the
schema says how its text is encoded (`StringEncoding`: `Utf8` or `Utf16`). A field stored
as `Dictionary` keeps each distinct text once for the whole database: it pays for a field
with few distinct values and costs memory and write time for identifiers, names and other
mostly distinct text, which stay `Plain`
([the measured figures](docs/decisions/strings.md#q04.3-where-should-identical-strings-share-storage)). The descriptor
is closed: a property it does not know is an error, not something to ignore. An entity
type may name the .NET class that represents it; this is optional.

A field may also hold more than one value. An owned type (`OwnedTypes`) is a group of
fields that an entity holds as one nested value; a `List`, a `Map` and a `Set` hold
elements, and a `Reference` holds the key of another entity, which is not checked. An
owned type does not contain itself, and a declaration nests at most 32 deep, counted
through collections and owned types together. An index may cover a field inside an owned value: its
part is then written as the path of field identities to it, such as `[5, 1]`. Without a
.NET class such an entity is a `LatticeRecord` that holds `LatticeOwnedValue`s and
collections. A record copies what is set into it. A List preserves order and duplicates.
A Map rejects duplicate keys. A Set keeps the first representation of equal members.
The schema determines equality for Maps and Sets, including lookups in the copies returned
by a read.

```json
{
  "SchemaVersion": 1,
  "EntityTypes": [
    {
      "Id": 1,
      "Name": "User",
      "ClrType": "MyApp.User",
      "Fields": [
        { "Id": 1, "Name": "Id", "Type": "Int64" },
        { "Id": 2, "Name": "Name", "Type": "String" },
        { "Id": 3, "Name": "Department", "Type": "String", "Nullable": true }
      ],
      "PrimaryKey": [1]
    },
    {
      "Id": 2,
      "Name": "Setting",
      "Fields": [
        { "Id": 1, "Name": "Id", "Type": "String" },
        { "Id": 2, "Name": "Section", "Type": "String" },
        { "Id": 3, "Name": "Name", "Type": "String" },
        { "Id": 4, "Name": "Value", "Type": "String" },
        { "Id": 5, "Name": "Priority", "Type": "Int32" }
      ],
      "PrimaryKey": [1],
      "Indexes": [{ "Id": 1, "Name": "BySectionAndName", "Fields": [2, 3] }]
    }
  ]
}
```

The descriptor is compiled once. The compiled schema can be saved and loaded, so an
application starts from the ready form:

```csharp
// At build or deployment time
var compiled = LatticeSchema.Compile(File.ReadAllText("directory.schema.json"));
compiled.Save("directory.schema.bin");          // or Save(stream)

// At startup
var schema = LatticeSchema.Load("directory.schema.bin");   // or Load(stream)
```

A compiled schema has a fingerprint, `schema.Fingerprint`: the same for the same
declarations on every platform, changed by anything that decides how data is laid out,
compared or kept unique, and not changed by a rename. Each entity type also has a
`LayoutFingerprint`, which covers only how its entities are stored. The saved form ends
with a digest of itself: a file that was changed in any byte is refused when it is
loaded.

Regenerate previously saved schemas from the JSON descriptor. Format
6 stores the complete key and enum policy. An older binary is refused
with `InvalidSchema`.

### Keys with several fields

List the field IDs in the order you will pass their values. For example, `"PrimaryKey": [3, 1]`
means that field 3 comes first in every lookup. Each field must be
required, distinct and immutable. Choose Guid, String or a
signed or unsigned integer of 8, 16, 32 or 64 bits. With one field
pass its value directly. With several, use `PrimaryKey.Create` for
both records and classes. A class declares the individual fields as
properties. Read the ordered declarations from
`LatticeEntityType.PrimaryKey`. A wrong count, null part or value
that does not fit is an argument error. Supply all parts in order.

For a pair of UUIDs, choose the example that matches the schema.
The first key uses two Guid fields. The second uses two String fields.

```csharp
var tenant = Guid.Parse("36ff6bb7-b032-49d5-9366-06e87d900fbb");
var item = Guid.Parse("ab500801-91d1-4536-b5fa-38733d7daa21");
var ids = PrimaryKey.Create(tenant, item);                               // Guid, Guid
var labels = PrimaryKey.Create(tenant.ToString("D"), item.ToString("D")); // String, String
```

Pass the matching key to `Get`, `TryView`, `CreateUpdate` or
`DeleteAsync`. No UUID parsing happens during lookup. A Guid uses
16 bytes. Each D string takes 36 bytes in UTF-8 or 72 in UTF-16.
The 64-byte threshold for copying text into a secondary index
applies to each encoded part separately. Longer text works too.
The fixed part of the entity, including its 32-byte header, must
still fit in 65,536 bytes.

Each String part follows its field's comparison. An integer argument
may have a different width if the value fits. In ordinary .NET code
`PrimaryKey.Equals` uses exact types and ordinal text. For example,
`PrimaryKey.Create(1, "a")` and `PrimaryKey.Create(1L, "a")` can find
the same entity under an Int64 and String key. A .NET `HashSet<PrimaryKey>`
keeps both. Use the declared integer types and a consistent text form
when building keys for your own collections.

Use `Get<T>(index)` with the exact type to read a part. A reference holds
the whole key and still counts as one field in an index search.
Use `PrimaryKey` for a required composite reference in a class.
For an optional reference use `PrimaryKey?` in a class and null in
a record when it has no value. A reference records the identity
even if its target is absent.

The [order sample](https://github.com/andrton/Moltaro.Lattice/blob/main/src/Moltaro.Lattice.Samples/Basics/CompositeKeySample.cs)
writes order 17 and resolves it through a shipment. Its output is
`East order 17 has state 9.` The status is an open enum code.

### Open enums

By default a plain enum accepts declared codes. A closed Flags
type accepts combinations of permitted bits. A disallowed code or
bit in a closed enum fails a write with `ValidationFailed`. Using
it in an index search throws `ArgumentException`.

If another system can send a new code before the application
knows its name, set `"Open": true` on the enum declaration. Any
value in the backing integer's range then works, including unknown
bits in Flags. Include a default case when switching on an open
enum. Indexes order codes numerically. A bound .NET enum still
has to match the schema's declared names, values, backing type
and Flags setting.
Read `LatticeEnumType.IsOpen` to see which rule the schema uses.

## Using the database

```csharp
await using var database = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
{
    PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
    Schema = schema,
});
```

### With a .NET class

The schema already knows the entity type of `User`, its key and
its fields:

```csharp
var users = database.Set<User>();

await users.InsertAsync(new User { Id = 1, Name = "Ada" });       // create

User? ada = users.Get(1);                                         // read: your own copy, or null

if (users.TryGet(1, out var user, out var revision))              // read with the revision
{
    user.Name = "Ada Lovelace";
    await users.ReplaceAsync(user, revision);                     // update, checked by revision
}

foreach (var item in users.Enumerate()) { }                       // enumerate
bool deleted = (await users.DeleteAsync(1)).Changed;              // delete
```

### By name, without a .NET class

Every entity type is available as records:

```csharp
var settings = database.Set("Setting");
var settingsSession = new LatticeSession();

await settings.InsertAsync(new LatticeRecord(settings.EntityType)
{
    ["Id"] = "ui.theme",
    ["Section"] = "ui",
    ["Name"] = "theme",
    ["Value"] = "dark",
    ["Priority"] = 10,
}, settingsSession);

foreach (var record in settings.Enumerate())
{
    Console.WriteLine($"{record["Name"]} = {record["Value"]}");
}
```

Both ways work on the same data and follow the same rules.

> **Keep view callbacks short and synchronous.** Do not wait, perform I/O or call
> any database from the callback. Calling `Dispose()` on the same database would
> deadlock because it waits for this reader to finish. For asynchronous work or
> I/O, use an owned copy from `Get` or `GetAsync` instead.

### Reading in place by name

A short synchronous viewer can work directly with the
fields of one written state. Resolve a field once when the same field is read frequently.

```csharp
if (settings.TryView("ui.theme", static view => view["Priority"].Get<int>(), out var priority))
{
    Console.WriteLine(priority);
}

var valueField = settings.EntityType.GetField("Value");
var theme = await settings.ViewAsync(
    "ui.theme", settingsSession, valueField,
    static (view, field) => view[field].GetString());
if (theme.Found)
{
    Console.WriteLine(theme.Result);
}
```

`ViewAsync` waits for the session before taking a view and advances it to the position
of the answer. The callback can read scalars, nested fields, collections and the stored
bytes of text or binary values. `GetPart` borrows a read-only span and `GetString`
returns an owned string. For a composite reference check `IsNull`, then use
`GetKeyPart(index)` to borrow one part at a time in primary-key order.
The same callback lifetime applies. A concurrent write can publish while the viewer reads its
original state. A viewer delays reclamation of memory retired while it is active, which can
delay a write or a child's application under memory pressure, new reads once all
protection slots are occupied, and closing. See the [view sample](src/Moltaro.Lattice.Samples/Basics/ViewSample.cs).

### Reading in place through a class

Reference the optional
`Moltaro.Lattice.Generators` build-time package, then declare a view for the entity
class. The compiler generates properties for the view. A nested view declaration
requires partial containing types.

```csharp
var users = database.Set<User>();
if (users.TryView(1L, static (UserView view) => view.Name.GetString(), out var name))
{
    Console.WriteLine(name);
}

[LatticeView(typeof(User))]
public readonly ref partial struct UserView;
```

Use `ViewAsync` with a session for the same position guarantees as reads by name.
When the schema is a file, include it as an `AdditionalFiles` item with a
`.schema.json` suffix to check field binding during the build. For a schema built
in code, the first view checks its fields against the database's schema.
`LatticeViewField` on the partial view selects Binary or List for a `byte[]`
property, supplies nullability for a borrowed field, or omits a CLR-only property
with `Ignore = true`. Nullable owned, List, Map and Set fields use
`LatticeOptionalView<TView>`. Check `HasValue` before using `Value`.

### Finding by index

Each index belongs to one entity type. In the schema above,
`Setting.BySectionAndName` orders settings by `Section` (field 2), then `Name` (field 3).

Name the index to search. Lattice never falls back to scanning every entity.
`IndexKey.Equal` matches one to four leading fields in index order. For a wider
index, this matches a prefix. Add `Range` on the next field, or use
`IndexKey.All.Range` for a range on the first field.

The search follows index order, with missing values last, or its exact reverse.
It returns each matching entity at most once, even across deletion and re-creation.
An unpaged search includes every entity that matches and keeps its indexed values
throughout the search. The result is not a snapshot.

Use the field's type or an exact numeric equivalent, such as an `int` for a
`Decimal` field. Lattice rejects conversions that require rounding. An integer
field rejects floating-point and `Decimal` values, even 42.0. Floating-point
and `Decimal` values cannot stand in for one another.

```csharp
var bySectionAndName = settings.Index("BySectionAndName");
foreach (var row in bySectionAndName.Find(IndexKey.Equal("ui", "theme")))
{
    Console.WriteLine(row["Value"]);
}

// All names in the section from "a" up to, but excluding, "z".
var range = IndexKey.Equal("ui").Range(IndexBound.Inclusive("a"), IndexBound.Exclusive("z"));
var page = await bySectionAndName.FindAsync(range,
    new LatticeFindOptions { Session = settingsSession, Reverse = true, Limit = 20 });
```

### Unique indexes

Several entities can have the same indexed values unless the index says
otherwise; an index over several fields compares them together, so the same login may
belong to one account in each tenant, here with the fields `Email`, `Tenant` and `Login`,
ids 5, 6 and 7, of an account:

```json
"Indexes": [
  { "Id": 1, "Name": "ByEmail", "Fields": [5], "Unique": true },
  { "Id": 2, "Name": "ByTenantAndLogin", "Fields": [6, 7], "Unique": true }
]
```

The master refuses a write that would give a value a second owner.
Nothing is written. `UniqueConstraintViolation` reports the index name,
the complete `AttemptedKey` in its declared types with the attempted
spelling, and the operation index for a batch. It does not disclose
the current owner's key. A value in
which any field is missing is not compared, so any number of entities may have no email.
Values are compared as the index orders them: a text by the comparison of its field. Of
writes of one value made at the same time, through the master or through a child, at most
one succeeds; a write of a value that another write still in progress takes or gives up
waits for it. A batch is checked on the state it leaves, so it may exchange two values, or
delete an entity and give its value to another.

### Writing several entities together

A single write is atomic for one
entity. Use a batch to add Ada and change the theme together. If the setting
is missing, skip both changes.
**We recommend `using var batch = database.CreateWriteBatch();`** so that an
early return or exception releases the space reserved for an unsubmitted batch.

```csharp
await AddUserAsync();

async Task AddUserAsync()
{
    using var batch = database.CreateWriteBatch();
    batch.Insert(new User { Id = 7, Name = "Ada" });
    if (!settings.TryGet("ui.theme", out var setting, out var settingRevision))
    {
        Console.WriteLine("No theme setting. No user added.");
        return;
    }

    setting!["Value"] = "light";
    batch.Replace(setting, settingRevision);
    var result = await batch.CommitAsync();
    Console.WriteLine($"Saved both changes at position {result.Position}.");
}
```

`using` is optional. It calls `Dispose()` when you leave the scope. If you
haven't submitted the batch, disposal discards the copied inputs and makes
their space available in the local memory budget immediately. Abandoning a
batch without disposal can tie up that space until garbage collection. The
operating system may see no immediate change in memory use.

Disposal never submits or cancels a write. Always await `CommitAsync` and
[check the outcome](#write-outcomes). If the setting changed since you read
it, `RevisionConflict` means neither change was made. Read it again before
deciding whether to build a new batch. Once you submit or dispose of a batch,
you cannot reuse it.
`Count` tells you how many operations you added, even after disposal. It
does not tell you whether they ran.

A batch accepts one operation per entity and may span entity types in one
database. The master executes the whole batch at one position or refuses
it as a whole. A child forwards it as one request and reports success
after applying all of it. No reader sees a change before its node reaches
that position. A read that starts once the node has reached it, such as a
read with the session of the commit, sees all the changes. A search or
enumeration that spans publication may see some entities before the change
and others after it.

Building a batch reserves local memory for its copies without entering the
write queue. A batch cannot read. If an addition cannot fit, it throws
`WriteRejected` with `Limit` set to `Memory`. Validation and encoding can
precede this refusal. Earlier operations stay in the batch. You can retry
the addition when space is available. `CommitAsync` checks capacity for
execution separately.

### Editing part of an entity

Create an update for an existing key, give it commands in
execution order and commit it once. Both the class set and the set by name take schema
field names. For example, with the User schema above and an existing user with Id 1:

```csharp
var edit = database.Set<User>().CreateUpdate(1L);
LatticeCommandResult renamed = edit.Assign("Name", "Ada Lovelace");
edit.Assign<string?>("Department", null);
await edit.CommitAsync();

Console.WriteLine(renamed.Changed);
```

Each command copies its operands when added. You can instead add the update
to a batch with `batch.Update(edit)` before either is submitted. A successful
addition consumes the update even if you abandon the batch. If the addition
is refused for memory, you can retry it with the same update. A command's
`Changed` result is available only after a successful commit, including local
application on a child, and stays available after batch disposal.
Assignment counts as a change even when the value compares equal. Removing an absent
Map key or Set member and adding an existing Set member leave the revision as it was when
the update has no other changes. A successful no-op still has a position.

### Master and children

A master and its read replicas can run in one process or in
several. Application code uses both through the same interface: a write through a master
is executed in place, a write through a child is sent to its master and executed there.

**The replication port must be reachable only from the nodes of the database.** This is a
precondition of every deployment with children. The engine authenticates nobody at that
port: its handshake checks that a peer is compatible — the same database, history, schema
and format — not who it is, and the engine adds no shared secret and no TLS of its own.
Whoever reaches the port can load the whole database, and write to it as a child does. Keep
it on a network, or behind rules, that only the master and its children reach.
A child also trusts the endpoint at `MasterUri`. Control who can change
that address and its name resolution. Use a trusted network or provide
authenticated encryption at the deployment boundary.
The decision and its reasons are in
[Q15](docs/decisions/replication-and-hosting.md#q15-configured-master-and-child-connection).

```csharp
var address = new Uri("lattice://localhost:7400");

await using var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
{
    PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
    Schema = schema,
    ListenUri = address,
});

// The child loads the schema and the whole database from the master, then follows it.
await using var child = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
{
    Role = LatticeRoleEnum.Child,
    PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
    MasterUri = address,
});
```

A database can outlive the request that opens it. Background maintenance,
the listener and replication workers run without the opening caller's
execution context. When `Validate` rejects a malformed `ListenUri` or
`MasterUri`, the error names the option and required format without
printing the supplied address.

A master and its children connect over TCP, in one process or in several. An address is
`lattice://host:port`. Use matching builds on both ends. Nodes using the
earlier frame protocol cannot connect to a node using version 2. With port 0
the system chooses a free port, and the open master reports it in its `ListenUri` property,
which is the address to give its children. A child that cannot reach its master, or
receives nothing from it, for `OpenTimeout`, 30 seconds by default, fails its open with
`Unavailable`; until then it keeps trying, so it may be started before its master. A load
that keeps arriving is not ended by the timeout, however long it takes, as long as each of
its frames, at most 64 KiB and a header of 32 bytes, arrives whole within the timeout.
If a child cannot hold its initial state, opening fails with `Unavailable`. An open
child short of memory or usable root slots pauses at the next change. It serves local
reads at its applied position and resumes in order when capacity returns on the same
connection.

**If the stream goes quiet.** Once open, a child waits up to 30 seconds
by default for each complete frame from the master. An idle master sends
a small heartbeat every 10 seconds, even when nobody writes. A heartbeat
does not advance the child's position or extend a write deadline.

If the wait expires, the child stays `Ready` and reports `Disconnected`
with reason `MasterTimeout`. This can happen even when the master sent
data, for example if the child was too busy to process it in time. Local
reads still see the last fully applied state. Check any outstanding
[write outcomes](#write-outcomes) and open a new child to resume replication.

Change the child's `MasterSilenceTimeout` if you need to detect a stalled
stream sooner or allow more time on busy nodes. A shorter interval can
disconnect a healthy child. The heartbeat interval is one third of the
timeout rounded down to whole milliseconds. Both roles validate the range
from three milliseconds to one day inclusive. Only the child uses the
setting. A partial frame does not restart the wait. Applying a change
or waiting for local memory does not count against it.

**If a child falls behind.** Suppose a child pauses for a long garbage collection
while orders keep arriving. The master keeps accepting writes. It saves one copy
of the changes the children still need and disconnects a child that falls too
far behind. Other children continue receiving changes.

After the master accepts a child, it can fall behind during the initial load
even when every frame arrives within `OpenTimeout`. If the master disconnects
it for this reason, `OpenAsync` fails with `Unavailable` and the instance
closes. Try opening a new child after the burst.

A child that was already open can still answer local reads. They may be stale.
Use a session when a read must include a particular write. If the child cannot
reach that position, the read fails. Dispose the disconnected child and open a
new one with the same options to load the current data. If a write was in flight,
check [its outcome](#write-outcomes) before deciding whether to repeat it.

<details>
<summary>When to adjust delivery settings on the master</summary>

Start with the defaults.
Change them only when a normal burst or a long initial load disconnects a
child you expect to keep.

- `PendingDeliveryByteLimit` defaults to the smaller of 32 MiB and one fifth
  of the memory budget in force at open, rounded down to whole bytes.
  Each child may need that much plus its single largest outstanding change.
  With a 32 MiB allowance, transactions of 40, 20 and 12 MiB fit. Another
  byte exceeds it. These sizes include transaction headers and exclude
  network framing. A larger allowance gives a child more room to catch up
  during bursts and lets the master hold more memory outside `MemoryLimit`.
  The history is shared by all children. Actual memory also includes
  partially filled blocks and bookkeeping.
- `SlowPeerTimeout` defaults to 30 seconds. A child must confirm that it has
  applied each change within that time from publication, even while loading.
  A load can keep receiving data and still miss this deadline. The same
  setting limits a stalled send and gives all connections together that
  long to finish when the master closes. The first deadline reached wins.
  Increase it for a long load under writes if the extra retention and longer
  shutdown are acceptable. This limit also applies to a stalled heartbeat send.

For example, on a master where a burst requires 40 MiB beyond the largest
transaction and a load under writes takes 45 seconds, these settings allow
some extra room.

```csharp
var address = new Uri("lattice://localhost:7400");
var masterOptions = new LatticeDatabaseOptions
{
    PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
    Schema = schema,
    ListenUri = address,
    PendingDeliveryByteLimit = 48L * 1024 * 1024,
    SlowPeerTimeout = TimeSpan.FromMinutes(1),
};
```

Use a positive byte count and a timeout greater than zero and at most one
day. Invalid values give `InvalidConfiguration`.

</details>

### Checking local status

Call `GetLocalStatus()` on either role, even while opening or closing.
For example, to find out why a child has stopped advancing, read its own
view of the connection and the last position it applied.

```csharp
var status = child.GetLocalStatus();
Console.WriteLine($"{status.ObservedAtUtc:u} {status.State} {status.Connection} {status.Reason}");
if (status.Position is { } applied)
{
    Console.WriteLine($"Last applied position {applied}");
}
if (status.Reason == LatticeStatusReasonEnum.MasterTimeout)
{
    Console.WriteLine("The child timed out waiting for a complete frame. Reopen it to resume replication.");
}
```

The call reads local memory and sends no request. A connected child can
lag, and a quiet connection tells you nothing about the master's health.
Counters can change independently during sampling. `ObservedAtUtc` tells
you when sampling ended. A missing number or position means it was
unavailable. Zero is a measurement.

Each call creates a new immutable object. Check status on demand or use
a timer with an interval that suits your application. Avoid a busy polling
loop. It consumes CPU, allocates continuously and can slow ordinary reads.

| Observation | What to check |
| --- | --- |
| `Connected` with `Memory` or `RootSlots` | The child is waiting for space to receive or apply a change. Check its budget and let long reads finish. The child resumes when space returns. |
| `Ready` and `Disconnected` | `MasterClosed` means the child validated an orderly end of the stream. `ConnectionLost` reports transport loss. `Unknown` means there is no more specific cause. Check [write outcomes](#write-outcomes) and replace the child. |
| `MasterTimeout` | The child could not receive a complete frame in time. Check the connection and the load on both nodes. |
| `WriteTimeout` | A forwarded write or status lookup timed out after the sender took it. The child disconnected. A timed-out lookup returns `Unknown`. Check [outstanding writes](#write-outcomes) on a connected node. |
| `Faulted` | The instance cannot serve further data operations. Inspect its status and close it. Resolve outstanding write outcomes before retrying. |

Compare `MemoryUsedBytes` with `MemoryLimitBytes`. The charge includes
reservations and can exceed the limit while a delete uses its reserve.
On a Ready master, `PendingDeliveryBytes` counts the bytes of retained
transactions once across children. It cannot tell you how far one child lags.

`QueuedWrites` counts admitted, unfinished writes on a Ready master.
On a Ready child it counts only writes still waiting for the sender.
An active send and requests awaiting replies are excluded. A batch
counts once.

On a Ready Durable master, `CheckpointFailures` counts the background
saves of the base that failed in a row; it returns to zero when one
succeeds. Writes go on meanwhile, but a reopen replays more journal.
A count that keeps growing points to a problem with PostgreSQL.

Check `MaintenanceFailure` separately. With `StoppedBeforeMutation`,
service can continue, but space may run short. With `IntegrityUncertain`,
the instance faults. Check `State` before interpreting a disconnection.
The maintenance result survives close. Closing still cleans up before
reporting the worker failure.

See [MasterAndChildSample](https://github.com/andrton/Moltaro.Lattice/blob/main/src/Moltaro.Lattice.Samples/Replication/MasterAndChildSample.cs)
for a local read after the master closes.

### Write outcomes

Suppose you delete a user and lose the reply. The key may have been
absent at the time. If someone creates a user with that key, a second
ordinary delete could remove the new user.

Every ordinary write gets a fresh `OperationId` automatically, with or
without a session. One batch has one ID. Keep the ID from the write
result or from the exception if the reply was lost. Lattice never
retries automatically.

Check `CommittedPosition` first when handling a failed write through a
child. If present, keep that position for your next read. The master has
already committed the write.

| Outcome | What the application can do |
| --- | --- |
| Success | Use the returned position. `Changed` can be false even on success. |
| `WriteRejected` | Check `Limit` and address the resource shortage. A failed addition leaves earlier batch members intact. |
| `Unavailable` | This attempt could not execute. Check the connection or admission delay. An earlier attempt with the same ID may still have run. |
| `IndeterminateOutcome` | Use the exception's `OperationId` to check the outcome on the master or a connected child. Keep the original request for a possible repeat. |
| `SynchronizationTimeout` with `CommittedPosition` | The master committed. Do not repeat the write. Wait for that position on a node of the same history before reading. |
| `OperationConflict` | The request differs from the original. Check the inputs associated with this ID. |
| `OperationExpired` or `HistoryMismatch` on repeat | The ID cannot be used here. Reconcile what happened before deciding whether to make a new write. |

**Looking up a write.** Call `await database.GetOperationStatusAsync(id)`
with just the ID. A connected child asks the master. Lookup never advances
a session or proves that a child has applied a write.

| State | What it means |
| --- | --- |
| `Committed` | `Result` contains the original write result. `CommandChanges` lists each update command's outcome in order, even across a batch. For a dependent read, advance your session to the result's position and pass it to the read. |
| `Rejected` | `Error` gives the original refusal, with `OperationIndex` and `IndexName` when applicable. Repeating won't recheck the condition. |
| `Pending` | A MemoryOnly master admitted the write. It may still be running or require an explicit repeat to finish. A Durable master reports `Unknown` until the write commits. |
| `Unknown` | No answer is available, for example on a disconnected child or after a lost status reply. The write may have committed. Check again on a connected node. |
| `Expired` | The ID can no longer resolve the outcome. Check application state before deciding on a new write. |

**Repeating the original request.** For a pending or unknown outcome,
you can explicitly resubmit with the same ID and exact inputs. The
[master and child sample](https://github.com/andrton/Moltaro.Lattice/blob/main/src/Moltaro.Lattice.Samples/Replication/OperationRetrySample.cs)
discards the first reply and shows why this is safe. With the User schema
above, try this on an unused key.

```csharp
const long key = 42;
var original = await database.Set<User>().DeleteAsync(key);
var session = new LatticeSession();
await database.Set<User>().InsertAsync(new User { Id = key, Name = "Ada" }, session);

var retry = LatticeSession.ForRetry(original.OperationId, session);
var repeated = await database.Set("User").DeleteAsync(key, retry);
Console.WriteLine(repeated.Changed); // False. The first delete found no user.
Console.WriteLine((await database.Set<User>().GetAsync(key, session)).Entity!.Name); // Ada
```

The repeat returns the original position. On a child, success waits for
both that position and the later insertion required by the session.
Use the original session for new work. Every write using `retry` reuses
the same ID. Preserve spelling, numeric types, revision conditions and
command order, even for keys that compare equal. Rebuild a submitted
update or batch from those original inputs. Cancelling a repeat cannot
stop an earlier attempt.

**Recovering after the caller exits.** If the caller might stop before
receiving a reply, set `OperationSubmitting` on the calling node to save
`id.ToString()` with each request outside the process. Use
`LatticeOperationId.Parse` to recover it. The callback runs once per
new write before submission, outside engine locks. Concurrent writes
can overlap, so keep a separate record for each request. If the callback
throws, that write fails before submission. The ID alone suffices for
lookup. To repeat, save the original inputs separately.

**Time and memory.** `OperationRetention` defaults to 15 minutes from
first admission. On a Durable master that is the commit of the write. A
write that never committed can be repeated with its ID for the retention,
counted from up to two minutes before the ID was issued. Repeats never
extend that time.
Increase the retention if an
application needs longer to recover. MemoryOnly keeps results under
`MemoryLimit`. Closing the master loses them and a replacement starts
a new history. Durable keeps receipts in PostgreSQL. Reopening respects
the original expiry, even if the configured retention has changed.
An expired receipt no longer authorizes a repeat. Its row can still
occupy storage until physical cleanup is available.

`OperationAdmissionTimeout` defaults to 20 minutes. It bounds waiting
for room to start a durable write, for an earlier matching attempt or
for space to retain a single delete at a full budget. On timeout,
joining an unresolved write gives `IndeterminateOutcome`. A write
that could not start gives
`Unavailable`. Allow more time if longer retention can delay reuse of
that space. Both options accept one tick through one day. The master
sets these intervals independently of transport and synchronization.

**When a write through a child takes too long.** By default the child
allows 30 seconds from queuing the write until it confirms the master's
answer. A whole batch shares that time. Neither progress nor other traffic
extends it. Cancellation can withdraw a queued write until the sender takes it.

If time runs out in the queue, the child removes just that write and reports
`Unavailable`. If the sender already took it, the child disconnects. Check
the outcome of each affected write separately. Even a failed send may have
reached the master. An answer confirmed in time stands, including an early
refusal while the child is still sending the rest of a large request.

A status lookup through a child uses the same deadline. A missed deadline
leaves the outcome `Unknown`, even when the lookup timed out in the queue.
A late reply cannot change the answer already returned. Check again on
the master or a connected child.

If a large batch routinely needs more time, increase the child's
`SlowPeerTimeout` to a positive interval of at most one day. That also
means waiting longer to detect a stalled write. The master uses its own
setting independently. A child's separate `MasterSilenceTimeout` can
end the connection sooner if it cannot receive complete frames in time.

After a confirmed commit, the child waits separately for local application.
The session's `SynchronizationTimeout` takes precedence over the database
setting, which defaults to 10 seconds. A supplied session advances to cover
the commit even if this wait fails. `SynchronizationTimeout` with a
`CommittedPosition` also covers a child closing, faulting or losing its
connection before it can confirm local application. The message explains
what ended that wait when the cause is known.

### Reading your own writes

A child follows its master as it applies each change. Two rules make
that safe to build on:

- A write through a child completes successfully once the child has applied it, so
  its next read sees it. If the child closes after confirming the master's commit
  but before confirming local application, the write ends in
  `SynchronizationTimeout` with its committed position. Do not submit the write
  again. Other children can catch up later.
- A `LatticeSession` carries "what I have already seen" from one operation to the next. An
  operation that takes a session first waits until the node that serves it has caught up,
  and fails with `SynchronizationTimeout` rather than answer from older data.

Between HTTP requests, keep the position in trusted server-side storage or
protect it against tampering before sending it to the client. Verify that
protection on return. Reject malformed positions (`LatticePosition.TryParse`
returns `false`) instead of starting a fresh session and losing the dependency.

```csharp
var session = new LatticeSession();

var forwardedUser = new User { Id = 1, Name = "Ada" };

// Written on one node ...
await master.Set<User>().InsertAsync(forwardedUser, session);

// ... and read on another: the read waits until that node has the write.
var readResult = await child.Set<User>().GetAsync(forwardedUser.Id, session);

// Use trusted position text to continue the session on the next request.
string text = session.MinPosition!.Value.ToString();
var nextRequest = new LatticeSession(LatticePosition.Parse(text));
```

The synchronous reads, `Get`, `TryGet`, `Enumerate` and an index's `Find`, take no session
and answer from what the node has. `GetAsync` and `EnumerateAsync` require a session.
`FindAsync` accepts one in its options. A result from `GetAsync` carries a position
even when the key is absent.

A request can also wait once and then read as often as it needs.

```csharp
await child.WaitForPositionAsync(session);
var copy = child.Set<User>().Get(forwardedUser.Id);
```

### Instance memory

`LatticeDatabaseOptions.MemoryLimit` covers the capacity the engine
owns for storage, preparing and publishing mutations, retained write outcomes
and active connections. It counts
whole native segments, including free space and the reserve, and backing kept for readers
or index growth. A write that cannot fit returns `WriteRejected` with `Limit` set to
`Memory`. A master keeps a small reserve for a single delete, one entity in one call,
which it takes only when nothing else is left, so that an application can free memory by
deleting; a batch never takes it. When every root slot is occupied or has exhausted its
generation and no new slot can be addressed, the limit is `RootSlots`. For a batch refused by either resource,
`OperationIndex` is null. Caller-owned data, managed enumeration workspace and the
master's retained delivery history are outside `MemoryLimit`.

### Closing a database

By the time a master or child reports `Closed`, it has stopped
admitting new reads and writes. A fresh uncancelled asynchronous read or write
with valid arguments reports `ObjectDisposedException` through its task.
This includes operations through sets obtained earlier, the first step of an
asynchronous enumeration and commits of prepared updates or batches. Await
successful completion of `CloseAsync` to know that the instance has released
its native memory.

### With dependency injection

The `Moltaro.Lattice.DependencyInjection` package registers
the database in the container as a singleton. A background service opens it when the
application starts, before a web application accepts requests, and closes it when the
application stops. Services take `ILatticeDatabase` from the container:

```csharp
using Moltaro.Lattice.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddLattice(new LatticeDatabaseOptions
{
    PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
    Schema = LatticeSchema.Load("directory.schema.bin"),
});

var app = builder.Build();

app.MapGet("/users/{id}", (long id, ILatticeDatabase database) =>
    database.Set<User>().Get(id) is { } user ? Results.Ok(user) : Results.NotFound());

app.Run();
```

A background service or any other class gets the database the same way, through its
constructor. Register the database before the background services that use it.

An application is not limited to one database. Besides the default one it can register
any number of named databases, masters and replicas alike; each is injected by its name:

```csharp
builder.Services.AddLattice("directory", directoryOptions);
builder.Services.AddLattice("settings", settingsOptions);

sealed class Report(
    [FromKeyedServices("directory")] ILatticeDatabase directory,
    [FromKeyedServices("settings")] ILatticeDatabase settings) { }
```

### ASP.NET Core Identity

*Contract only; the stores are not implemented yet.* The
`Moltaro.Lattice.AspNet.Identity` project keeps the users and roles of a standard ASP.NET
Core Identity application in a Lattice database: `AddLatticeStores()` where the Entity
Framework stores would be registered. The schema stays with the application.
`LatticeIdentitySchema` provides a default declaration of the Identity data, which an
application uses as it is or saves, extends for its own user class and its own entity
types, and compiles itself. If the schema lacks a required field, index
or entity type or declares one differently, `LatticeIdentitySchema.Validate`
throws `LatticeException` with `InvalidSchema`. The message lists the
differences.
Without a container, or to control the moment yourself, create the database first and
open it later: `LatticeDatabase.Create(options)`, then `await database.OpenAsync()`.

Runnable versions live in [src/Moltaro.Lattice.Samples](src/Moltaro.Lattice.Samples);
the [tests](src/Moltaro.Lattice.Tests) show the behavior case by case. The
[README of the samples](src/Moltaro.Lattice.Samples/README.md) orders them as a learning
path, from simple to complex.

## Database model

- One database instance opens one database with its own schema and entities.
- An entity belongs to an entity type declared in the schema and is addressed by its
  immutable primary key.
- Reads are served from local memory. Ordinary reads return owned copies, and a
  synchronous protected viewer can read one state in place. A revision read with an
  entity lets a later write detect intervening changes.
- One master executes all writes. Children load the whole database from the master,
  apply its changes and serve reads locally; a child can lag behind its master.
- A revision identifies one state of one entity. A position says how far a database
  history has been applied. An operation ID identifies a submitted write.
- A child requires explicit `MemoryOnly`. A master defaults to `Durable`
  and requires a persistence provider in that mode.

## Public API

| Namespace | Type | Purpose |
| --- | --- | --- |
| `Moltaro.Lattice` | `LatticeDatabase` | Entry point: `OpenAsync`, or `Create` and open later. It ships in the engine package `Moltaro.Lattice.Engine`; every other type of this namespace is in the core library |
| | `LatticeDatabaseOptions` | Role, persistence mode, schema and addresses of one instance, its timeouts, its memory budget and the limits of a read |
| | `ILatticePersistenceProvider`, `ILatticePersistenceSession` | Open one store, hold leadership, record outcomes, stream committed changes and keep the saved base |
| | `LatticePersistenceHead`, `LatticePersistenceAdmission`, `LatticePersistenceDecision`, `LatticePersistenceReceipt`, `LatticeJournalEntry`, `LatticeSavedRoot` | Exchange the starting position, request identity, decisions, receipts, journal entries and saved entities with the engine |
| | `ILatticeDatabase` | Access to sets and batches, state, `GetLocalStatus()`, the address a master listens at, open and close |
| | `LatticeDatabaseStatus` | One immutable observation of this instance, including its connection, current reason for a pause or loss and any automatic maintenance failure |
| | `PrimaryKey`, `LatticeKeyPart` | An immutable composite identity or reference and the value of one part |
| | `LatticeRevision` | Opaque token of one entity state, used for conditional writes |
| | `LatticePosition` | How far a database history has been applied. Returned by writes, GetAsync, ViewAsync and FindAsync |
| | `LatticeOperationId` | An opaque identity for a single write or a whole batch |
| | `LatticeOperationStatus`, `LatticeOperationStateEnum` | The outcome known for an ID, returned by `GetOperationStatusAsync` |
| | `LatticeSession` | The position related operations depend on. `ForRetry` binds a separate session to one submitted write |
| | `LatticeException` | Failures, told apart by `LatticeErrorEnum` |
| `Moltaro.Lattice.Schema` | `LatticeSchema` | Compiled schema: `Compile`, `Save`, `Load` |
| | `LatticeEntityType`, `LatticeField`, `LatticeIndex` | Entity types, their fields and secondary indexes |
| | `LatticeValueDeclaration`, `LatticeEnumType`, `LatticeOwnedType` | What a field, an element, a key or a value holds: its type, nullability and text policies; the enum types and the owned types of the schema |
| | `LatticeIndexPart` | One part of an index key: a field of the entity type, or the path to a field inside an owned value |
| | `LatticeFingerprint` | The fingerprint of a schema and the layout fingerprint of an entity type |
| `Moltaro.Lattice.Access` | `ILatticeSet<TEntity>` | Entities as objects of a .NET class |
| | `ILatticeSet`, `LatticeRecord`, `LatticeOwnedValue` | Entities by name, as records, and the owned values a record holds |
| | `LatticeRecordView`, `LatticeValueView`, `LatticeViewFunc`, `LatticeViewResult` | Scoped access to one entity, its owned values and collections, and the result of the viewer |
| | `LatticeViewAttribute`, `LatticeViewFieldAttribute`, `LatticeOptionalView<TView>` | Generated typed views for a .NET class and access to nullable borrowed values |
| | `ILatticeIndex<TEntity>`, `IndexKey`, `IndexBound` | Finding entities through a declared secondary index |
| | `LatticeUpdate`, `LatticeCommandResult` | Ordered field assignments and collection edits for one entity, with each command's result after commit |
| | `LatticeWriteResult` | The operation ID, original position and whether the write changed any data |
| | `ILatticeWriteBatch` | Several writes, also of different entity types, executed together or not at all |
| `Moltaro.Lattice.DependencyInjection` | `AddLattice` | Registration in a dependency injection container; a separate package |
| `Moltaro.Lattice.PostgreSql` | `LatticePostgreSqlProvider` | Chooses a dedicated PostgreSQL schema for a Durable master |
| `Moltaro.Lattice.AspNet.Identity` | `AddLatticeStores`, `LatticeIdentitySchema` | Storage for ASP.NET Core Identity; contract only, not published yet |

Live recovery after a storage failure, automatic child reconnection,
schema migration and remote instance status are planned.
A query language is not planned for the first version.

## Repository layout

| Path | Contents |
| --- | --- |
| `src/Moltaro.Lattice.slnx` | Product solution with libraries, tests, samples and the measurement program |
| `src/Moltaro.Lattice` | The core library; its folders are its namespaces |
| `src/Moltaro.Lattice.Tests` | Tests of the public contract: the schema, and scenario tests of reads, writes, master and child, which run on the engine |
| `src/Moltaro.Lattice.Engine` | The engine depends only on the core library and .NET. It includes the native arena, root table and layouts that store owned values, Lists, Maps, Sets and references. It serves reads by primary and secondary index, executes writes and batches on a master and handles the transport for child loading, replication and forwarding. `LatticeDatabase` opens an instance. |
| `src/Moltaro.Lattice.Engine.Tests` | Tests of the engine, including its internal mechanisms |
| `src/Moltaro.Lattice.PostgreSql` | PostgreSQL catalog, write journal, saved base and operation receipts |
| `src/Moltaro.Lattice.PostgreSql.Tests` | Provider tests and shared [persistence scenarios](https://github.com/andrton/Moltaro.Lattice/blob/main/docs/work/epic-1/test-lanes.md) |
| `src/Moltaro.Lattice.TestNode` | Unshipped process for restart and shutdown tests |
| `src/Moltaro.Lattice.DependencyInjection` | Dependency injection support |
| `src/Moltaro.Lattice.DependencyInjection.Tests` | Tests of the dependency injection support |
| `src/Moltaro.Lattice.AspNet.Identity` | Storage for ASP.NET Core Identity: the contract; the stores are not implemented yet |
| `src/Moltaro.Lattice.AspNet.Identity.Tests` | Tests of the Identity storage; most are written ahead and skipped. Includes Microsoft's Identity specification tests, see [third-party notices](THIRD-PARTY-NOTICES.md) |
| `src/Moltaro.Lattice.TestSupport` | Code shared by the test projects; never shipped |
| `src/Moltaro.Lattice.Measurements` | The measurement program: the reference fixture, the scenarios and their manifests. Started by hand; never shipped and not a test project |
| `src/Moltaro.Lattice.Samples` | Runnable usage samples |
| `src/Prototypes` | [Synthetic experiments](src/Prototypes/README.md), isolated from the product solution |
| `docs/design`, `docs/decisions` | [Engine design reference](docs/design/README.md), decisions, measurements and planning handoff |
| `docs` | [Documentation](docs/README.md): product documentation and [current work](docs/work/README.md) |
| `AGENTS.md` | [How the project is built](AGENTS.md): architectural principles, code style and working rules, for people and coding agents |

Inside the core library:

| Folder | Responsibility |
| --- | --- |
| (root) | The database interface, its options, state and errors, positions, revisions and sessions |
| `Schema` | Schema model, JSON compilation, binary save and load |
| `Access` | Sets, records, write batches, the kind of a write and the binding of .NET classes to entity types |

## Building

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download). Run the commands
from the `src` directory.

```bash
dotnet build
```

```bash
dotnet test
```

```bash
dotnet run --project Moltaro.Lattice.Samples
```

## Package

A release publishes four packages to [nuget.org](https://www.nuget.org).
`Moltaro.Lattice` is the public contract. `Moltaro.Lattice.Engine` adds
`LatticeDatabase` and brings the contract with it. `Moltaro.Lattice.DependencyInjection`
supports container registration. `Moltaro.Lattice.Generators` provides typed
protected views at build time. The first release is pending.

Until the first release, use a project reference as in the [quick start](#quick-start).
See [branches and releases](docs/work/branches.md) for the release procedure.

## License

[Apache License 2.0](LICENSE)
