# Hosting a database

How to keep a master's data in PostgreSQL, size its memory, close it, and register it in an
application with dependency injection.

## Keeping data in PostgreSQL

A master defaults to `Durable` and then needs a persistence provider; without one, opening
fails with `InvalidConfiguration`. The PostgreSQL provider keeps one database in a dedicated
PostgreSQL schema. The [README](../../README.md#reopen-a-postgresql-database) shows how to
open and reopen one; the [PostgreSQL sample](../../src/Moltaro.Lattice.Samples/Hosting/PostgreSqlSample.cs)
runs it.

**Several databases in one PostgreSQL database.** Give each its own schema name, such as
`inventory` and `orders`, with the same connection string. A name registered in dependency
injection is local to your application and does not choose the store.

**First and later opens.** On the first open the provider creates its PostgreSQL schema, so
the role needs permission to create one, and the schema must be absent until then. On later
opens omit the Lattice schema or supply the same saved definition.

| Error on open | Meaning and what to do |
| --- | --- |
| `InvalidSchema` | The supplied Lattice schema differs from the stored one. |
| `InvalidConfiguration` | The store does not exist and no Lattice schema was supplied. |
| `Unavailable` | The PostgreSQL schema exists but is incomplete, or another master holds the store; the message gives the reason. Check the selected database and schema. Never drop a schema to work around an open error. |

If the connection failed while the store was being created, the server may already have
committed it. Restore connectivity and open the same store with the original schema.

**One master per store.** Leadership is a lock held by a PostgreSQL session for the life of
the master. Stop the old master before starting its replacement. Use a direct connection: a
proxy that pools connections per transaction cannot keep the lock. After a crash, the
server's detection of dead connections decides how soon it releases leadership.

**Opening takes time.** Before it serves requests, the master loads its saved base, replays the
journal written after it and builds the indexes. `OpenTimeout`, 30 seconds by default,
includes all of that; increase it when a larger database needs more time, at the cost of
reporting a failed open later.

**The saved base.** In the background the master saves the entities that changed into the
base and then removes the journal the base covers. It starts once 64 MiB of journal has been
written since the last save (`CheckpointJournalBytes`) or five seconds after the first change
that is not saved yet (`CheckpointAge`). Lower either to shorten a reopen after a crash
during heavy writes, at the cost of more writing to PostgreSQL. A save that fails is tried
again later and never stops the master.

**Closing saves the rest.** A durable master's close first saves the entities that changed
since its last background save, so that the next open loads the saved base and replays no
journal. That makes the close as long as writing them to PostgreSQL takes: little after
ordinary use, longer after a bulk import that wrote faster than the background save could
follow. Cancelling the `CloseAsync` token stops only your wait, not the save. If the save
fails, or the process ends before it finished, nothing is lost: the next open replays the
journal instead.

If the open is
cancelled or times out during connection negotiation, the driver may hold a socket until
negotiation ends or its own `Timeout` (15 seconds by default) expires. That connection never
runs store commands or takes leadership, but rapid retries can tie up several sockets.

**When storage fails.** A successful write has both a committed PostgreSQL transaction and a
published result in memory. The master commits each group of writes, with the outcomes of
their operation IDs, in one transaction sent in one round trip. If storage fails during a
write, the master faults: close it and
reopen the same store. An `IndeterminateOutcome` means PostgreSQL may have committed the
write; look its operation ID up after reopening instead of submitting a new write, which could
apply the change twice ([writes and outcomes](writes-and-outcomes.md#when-the-reply-is-lost)).

`PersistenceAttemptTimeout`, five seconds by default, bounds each provider attempt after
opening; a lookup of an outcome and a commit each have their own deadline. Increase it for a slow store, at the
cost of detecting a failure later. A lookup that cannot finish in time returns `Unknown`.

## Memory

`MemoryLimit` covers what the engine owns: storage, preparing and publishing writes, kept
write outcomes and active connections. It counts whole native segments, including free space,
the reserve, and backing kept for readers or index growth. Your own objects, managed
enumeration workspace and the master's delivery history for children are outside it.

A write that cannot fit fails with `WriteRejected` and `Limit` set to `Memory`. A master keeps
a small reserve for a single delete of one entity, so that you can free memory by deleting; a
batch never takes it. When every root slot is in use or worn out and no new one can be
addressed, `Limit` is `RootSlots`.
See the [memory limit sample](../../src/Moltaro.Lattice.Samples/Limits/MemoryLimitSample.cs).

## Closing

Await `CloseAsync`. Once an instance reports `Closed` it admits no
new reads or writes: a new asynchronous operation reports `ObjectDisposedException` through
its task, including operations through sets obtained earlier and commits of prepared updates
or batches. When `CloseAsync` completes successfully the instance has released its native
memory.

Closing a MemoryOnly master loses its data and its write outcomes.

## Dependency injection

The `Moltaro.Lattice.DependencyInjection` package registers the database as a singleton. A
background service opens it when the application starts, before a web application accepts
requests, and closes it when the application stops. Register the database before the
background services that use it.

```csharp
builder.Services.AddLattice(new LatticeDatabaseOptions
{
    PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
    Schema = LatticeSchema.Load("directory.schema.bin"),
});

app.MapGet("/users/{id}", (long id, ILatticeDatabase database) =>
    database.Set<User>().Get(id) is { } user ? Results.Ok(user) : Results.NotFound());
```

An application may register any number of named databases, masters and children alike, and
inject each by its name:

```csharp
builder.Services.AddLattice("directory", directoryOptions);
builder.Services.AddLattice("settings", settingsOptions);

sealed class Report(
    [FromKeyedServices("directory")] ILatticeDatabase directory,
    [FromKeyedServices("settings")] ILatticeDatabase settings) { }
```

Without a container, or to choose the moment yourself, create the database first and open it
later: `LatticeDatabase.Create(options)`, then `await database.OpenAsync()`.

## ASP.NET Core Identity

*Contract only; the stores are not implemented yet.* `Moltaro.Lattice.AspNet.Identity` keeps
the users and roles of an ASP.NET Core Identity application in a Lattice database: call
`AddLatticeStores()` where the Entity Framework stores would be registered. The schema stays
with the application. `LatticeIdentitySchema` provides a default declaration that you use as
it is, or extend for your own user class and entity types. If a schema lacks or changes a
required field, index or entity type, `LatticeIdentitySchema.Validate` throws
`LatticeException` with `InvalidSchema` and lists the differences.
