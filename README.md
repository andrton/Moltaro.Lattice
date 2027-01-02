# Moltaro.Lattice

A schema-driven in-memory object database for .NET: compact storage, low-allocation reads,
one master that executes writes, local read replicas and PostgreSQL persistence.

## What it is, and what it is not

Lattice keeps hot data in memory, outside the managed heap, and answers reads from local
memory without a network call. It is for data that a few threads change now and then and
that is read very often.

One database has one master. The master executes every write. A child is a read replica: a
full copy of the database in its own memory, in the same process or another. It applies the
master's changes and can lag behind. A write called on a child is sent to the master,
executed there, and its result returned to the caller, so application code is the same on
both. Think of a child as a cache that never misses and that you never have to invalidate.

PostgreSQL makes the master durable: every write is committed there before it succeeds, and
a reopened master rebuilds its data from it. Data that may disappear when the master closes
can use `MemoryOnly` instead.

Lattice is not a distributed database that accepts a write on any node. There is no second
master, and a child never executes a write by itself. When a child cannot reach its master,
a write fails with `Unavailable` or, if the outcome is unknown, `IndeterminateOutcome`; local
reads go on.

## Status

The samples and tests run on the engine. Nothing has been released yet, and the public
contract may still change.

Works today:

- Entity classes and records by name, with all key types, scalar and enum fields, owned
  values, Lists, Maps, Sets and references.
- Reads of owned copies by primary key or by a value of a unique index, reading in place, and
  searches through declared indexes, by conditions on one index or on several, with paging in
  either direction. An index can also find an entity by a member of a List, a Set or a Map, such as
  a product by [any of its barcodes](docs/guide/reading.md#one-of-several-values-an-entity-has),
  take the beginning of a text, and [count the matches](docs/guide/reading.md#how-many-match) without reading them.
- Whole-entity writes, field assignments and collection edits, alone or in atomic batches;
  unique indexes; a version on the entity that refuses saving a stale copy; an ID for every
  write to look up its outcome or repeat it safely.
- [Named advisory locks](docs/guide/advisory-locks.md) across the master and
  its children. Callers using the same name can share a lock for reading or
  take it exclusively for editing. A child catches up through the grant
  position before the call succeeds. The locks of a child that dies or
  freezes go to the next callers.
- Children that load the whole database over TCP while the master keeps writing, build their
  own indexes, apply changes in order and forward writes.
- A child that loses its master connects again by itself. It goes on from its position while the
  master still holds what it lacks, and otherwise loads the database again, with the application's
  objects still in use.
- A required database name, the same on the master and its children: a child refuses a master
  of another database, and a durable store keeps the name it was created with.
- A durable master in PostgreSQL that survives a restart, saves its base in the background,
  removes the journal the base covers and the kept write outcomes once they expire, and
  local status and a memory budget on every instance.
- [Storage for ASP.NET Core Identity](docs/guide/identity.md): `UserManager`, `SignInManager`
  and `RoleManager` keep users and roles in a Lattice database, on a master, through its children
  and in PostgreSQL.

Not yet:

- A master that cannot reach PostgreSQL within its recovery wait faults; you close and reopen it.
- There is no schema migration.
- Lattice does not keep the tables of your own application in memory yet. That is
  [planned next](docs/guide/application-tables.md).

> **The replication port has no authentication and no TLS.** Whoever reaches it can read the
> whole database and write to it. Make it reachable only from the database's own nodes. The
> database name keeps a child from loading another database through a wrong address; it is not
> a secret.
> See [master and children](docs/guide/replication.md#security-of-the-replication-port).

## Quick start

With the .NET 10 SDK, run the [samples](src/Moltaro.Lattice.Samples/README.md) from the
repository root:

```sh
cd src
dotnet run --project Moltaro.Lattice.Samples
```

To try a database in your own .NET 10 console project, reference
`src/Moltaro.Lattice.Engine/Moltaro.Lattice.Engine.csproj` and use this program. It needs no
server, prints `dark` and closes the database when it ends.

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
    DatabaseName = "settings",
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

Every instance names its database in `DatabaseName`. A name has one to 63 characters, each a
lowercase ASCII letter, a digit, `-` or `_`, and starts with a letter, such as `orders` or
`billing_eu-2`. There is no default. A master and its children use the same name, and a
durable store keeps the name it was created with.
[Naming the database](docs/guide/replication.md#naming-the-database) says what happens when
they differ.

### Reopen a PostgreSQL database

The default for a master is `Durable`, which needs a persistence provider. Reference
`Moltaro.Lattice.PostgreSql` as well. With `using Moltaro.Lattice.PostgreSql;`, the
`schema` of the quick start and a connection string to a disposable PostgreSQL database:

```csharp
var provider = new LatticePostgreSqlProvider(connectionString, "inventory");
LatticeWriteResult saved;
await using (var first = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
{
    DatabaseName = "inventory",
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
    DatabaseName = "inventory",
    PersistenceProvider = provider
});
Console.WriteLine(reopened.Set("Setting").Get("ui.theme")!["Value"]);
Console.WriteLine(reopened.Position == saved.Position);
```

This prints `dark` and `True`. The first open creates the dedicated PostgreSQL schema
`inventory`; a reopen loads the saved Lattice schema and the data. The store keeps the
`DatabaseName` it was created with, and an open under another name is refused. Only one master
can hold a store at a time. [Hosting a database](docs/guide/hosting.md#keeping-data-in-postgresql) says
what each open error means, and what to do
[when PostgreSQL cannot be reached](docs/guide/hosting.md#when-postgresql-cannot-be-reached).

## Schema

A JSON descriptor declares the entity types, their fields, primary keys and indexes. Every
item has a stable `Id`, which a rename keeps. An entity type may name its .NET class.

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

Compile it once with `LatticeSchema.Compile`, save the compiled form with `Save`, and load it
at startup with `LatticeSchema.Load`. The [schema guide](docs/guide/schema.md) covers binding a
class, text settings, nested values, keys with several fields, versions, open enums and unique
indexes.

## Using the database

From here on the examples use the schema of the previous section, not the one of the quick
start: `schema` is that schema compiled, and `database` a database opened with it.

### Entities as classes or by name

Every operation exists twice, with the same rules: for a .NET class, and for records
addressed by name. The class of `User` above is an ordinary class with `Id`, `Name` and
`Department` properties. `ClrType` names a class by its full name, so this one is declared
in the namespace `MyApp`.

```csharp
var users = database.Set<User>();
await users.InsertAsync(new User { Id = 1, Name = "Ada" });

if (users.TryGet(1L, out _, out var revision))
{
    var rename = users.CreateUpdate(1L);
    rename.Assign("Name", "Ada Lovelace");
    await rename.CommitAsync(revision);   // fails if someone changed Ada meanwhile
}

var settings = database.Set("Setting");
await settings.InsertAsync(new LatticeRecord(settings.EntityType)
{
    ["Id"] = "ui.theme", ["Section"] = "ui", ["Name"] = "theme", ["Value"] = "dark", ["Priority"] = 10,
});
LatticeRecord? theme = settings.Get("ui.theme");
```

A read returns your own copy: nothing you hold changes when the database changes, and editing
it changes nothing until you write it. `Get` returns null for an absent key. Upsert, delete,
enumeration and reading in place without a copy are in the [reading guide](docs/guide/reading.md).

### Finding by index

Name the index to search. Lattice never falls back to scanning every entity.

```csharp
var bySectionAndName = settings.Index("BySectionAndName");
foreach (var row in bySectionAndName.Find(IndexKey.Equal("ui", "theme")))
{
    Console.WriteLine(row["Value"]);
}
```

`IndexKey.Equal` matches up to four leading fields of the index, `ThenEqual` each field after them,
and a range or the beginning of a text can follow on the next field. One field can have several
values, any of which matches: `IndexKey.In(["ui", "mail"])` finds the settings of both sections. A
search can take conditions on other indexes too
([several conditions at once](docs/guide/reading.md#several-conditions-at-once)).
Searches page in either direction and return each entity at most once. `Count` gives the number of
matches without copying them.

Use `Find` when several entities can match. When an index is unique, for example one on a login,
`Get(IndexKey.Equal("ada"))` on it reads the one account with that login; it returns null when nobody
has the login ([one entity by a unique value](docs/guide/reading.md#one-entity-by-a-unique-value)).

### Several writes together

One write is atomic for one entity. Several writes are atomic only as one batch, which may
span entity types.

```csharp
using var batch = database.CreateWriteBatch();
batch.Insert(new User { Id = 7, Name = "Grace" });
batch.Upsert(new LatticeRecord(settings.EntityType)
{
    ["Id"] = "ui.owner", ["Section"] = "ui", ["Name"] = "owner", ["Value"] = "Grace", ["Priority"] = 1,
});
await batch.CommitAsync();
```

The master executes the whole batch at one position or refuses all of it.

### Editing part of an entity

An update assigns fields or edits collections of one existing entity, without rewriting the
rest.

```csharp
var edit = users.CreateUpdate(1L);
edit.Assign("Department", "Research");
await edit.CommitAsync();
```

When a write fails or its reply is lost, its operation ID tells you what happened and lets you
repeat it safely; see [writes and their outcomes](docs/guide/writes-and-outcomes.md).

## Master and child

```csharp
var address = new Uri("lattice://localhost:7400");

await using var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
{
    DatabaseName = "settings",
    PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
    Schema = schema,
    ListenUri = address,
});

// The child loads the schema and the whole database from the master, then follows it.
await using var child = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
{
    DatabaseName = "settings",
    Role = LatticeRoleEnum.Child,
    PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
    MasterUri = address,
});
```

The master and the child name the same database. A child refuses a master of another name: its
open fails at once with `InvalidConfiguration`, so a wrong address cannot fill it with another
database.

A child answers reads from what it has applied, which may lag behind the master. If it loses
its master it keeps answering local reads and connects again by itself. While it loads the
database again, its reads wait, for two seconds by default, and then fail until the load is over.
[Master and children](docs/guide/replication.md) covers the database name, delivery settings,
local status and what to do when a child cannot go on.

## Reading your own writes

Every write returns the position at which it took effect. Carry that position to the next
request and wait for it once on the node that serves it. The wait ends when the node has
the write, or fails with `SynchronizationTimeout`; it never lets you read older data as
current.

```csharp
var written = await master.Set<User>().InsertAsync(new User { Id = 2, Name = "Edsger" });

// On another node: wait once for the write, then read as usual.
await child.WaitForPositionAsync(written.Position);
User? read = child.Set<User>().Get(2L);
```

Reads answer at once from what the node has, except while a child loads the database again. A
write through a child completes after the child has applied it, so its next read sees it.

## More

- [User guide](docs/guide/README.md): schema, reading, writes and outcomes, replication,
  hosting, ASP.NET Core Identity.
- [Samples](src/Moltaro.Lattice.Samples/README.md): a learning path from simple to complex,
  runnable with `dotnet run`.
- [Documentation](docs/README.md): the [architecture](docs/design/architecture.md), the
  [engine design reference](docs/design/README.md), the
  [decision records](docs/decisions/README.md) and the [current work](docs/work/README.md).
- [How the project is built](AGENTS.md): principles, code style and working rules.

## Building

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download). From `src`:

```bash
dotnet build
dotnet test
dotnet run --project Moltaro.Lattice.Samples
```

## Packages

A release publishes to [nuget.org](https://www.nuget.org) `Moltaro.Lattice`, the public
contract; `Moltaro.Lattice.Engine`, which adds `LatticeDatabase`; `Moltaro.Lattice.PostgreSql`,
the PostgreSQL provider; `Moltaro.Lattice.DependencyInjection`, registration in a container;
`Moltaro.Lattice.AspNet.Identity`, the storage for ASP.NET Core Identity; and
`Moltaro.Lattice.Generators`, typed views at build time. The first release is pending:
until then use a project reference as in the [quick start](#quick-start). For the generator,
import its build file from a clone of this repository, as the
[reading guide](docs/guide/reading.md#generated-views-for-a-class) shows:

```xml
<Import Project="..\Moltaro.Lattice\src\Moltaro.Lattice.Generators\UseGenerator.targets" />
```

[Branches and releases](docs/work/branches.md) describes the release procedure.

## License

[Apache License 2.0](LICENSE). Third-party notices are in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
