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
`inventory` and `orders`, with the same connection string. The schema name of the provider
chooses the store. `DatabaseName` does not: it is checked against the name the store was
created with. A key registered in dependency injection is local to your application and does
not choose the store either.

**The store keeps its name.** A store is created with the `DatabaseName` of the master that
creates it, and every later open must give the same name. Suppose the master of `orders` is
given the PostgreSQL schema of `billing` by mistake:

- While the master of `billing` runs, it holds the store, and the open fails at once with
  `Unavailable`: the message says that another master owns the store.
- When no master holds the store, the open fails at once with `InvalidConfiguration`, whose
  message names the name the store was created with and the name the master was given.

Either way the store is left as it was, and the master of `billing` keeps running or starts
later as usual.
Correct the schema name of the provider or the master's `DatabaseName`, whichever is wrong.

A store cannot be renamed. A database under another name is a new store, and its data would
be copied into it by an offline tool that is planned and not built yet. Until then, keep the
name the store was created with.

**First and later opens.** On the first open the provider creates its PostgreSQL schema, so
the role needs permission to create one, and the schema must be absent until then. On later
opens omit the Lattice schema or supply the same saved definition.

When an open fails, the message of the exception says which of these causes it was:

| Error on open | Cause | What to do |
| --- | --- | --- |
| `InvalidSchema` | The supplied Lattice schema differs from the stored one. | Supply the saved definition, or none. |
| `InvalidConfiguration` | An option breaks its rule, such as a missing `DatabaseName`. | Correct the option. |
| `InvalidConfiguration` | The store does not exist and no Lattice schema was supplied. | Supply the schema to create the store, or correct the schema name of the provider. |
| `InvalidConfiguration` | The store was created under another `DatabaseName`. | Correct the schema name of the provider or `DatabaseName`, as above. |
| `InvalidConfiguration` | The master cannot listen at its `ListenUri`. | Choose an address this machine can listen at; the message gives the reason the system reports. |
| `InvalidConfiguration` | The connection string, or the `PGOPTIONS` environment variable, sets a server setting the provider fixes. | Remove the setting there ([connection settings](#connection-settings)). |
| `Unavailable` | Another master holds the store. | Stop that master first. After its machine was lost, try again for a short while. |
| `Unavailable` | The server could not be reached or refused the connection. | Read the driver's reason in `InnerException`, and check the connection string. |
| `Unavailable` | The PostgreSQL schema exists but is incomplete. | Check the selected database and schema. |

Never drop a schema to work around an open error.

An open refused for its name or its schema changes nothing in the store.

If the connection failed while the store was being created, the server may already have
committed it. Restore connectivity and open the same store with the original schema.

**What the server needs.** PostgreSQL 14 or later, built with lz4, which the official
packages and images are. A durable master holds two connections: one that commits writes and
holds leadership, and one that saves the base in the background.

**A server across a network.** Npgsql's default `SSL Mode` does not check the server's
certificate. To reach a remote PostgreSQL server, add `SSL Mode=VerifyFull` to the
connection string: the connection is then encrypted, and the server's certificate and host
name are verified. If that check fails, the open fails at once with `Unavailable`, and the
driver's reason is in its `InnerException`. When the server's certificate comes from a
certificate authority the machine does not trust, name that authority's certificate with
`Root Certificate=<file>`.

**One master per store.** Leadership is a lock held by the master's PostgreSQL session. If
that session ends while the master lives, the master takes the lock again on a new session
unless another master took the store meanwhile. Stop the old master before starting its
replacement. Use a direct connection: a proxy that pools connections per transaction cannot
keep the lock.

When the master's process ends, its connection closes and the store is free almost at once.
When its machine stops or the network path drops, PostgreSQL needs about 11 seconds to notice.
Until then a replacement's open fails with `Unavailable`, saying that another master owns the
store: try again.

**The connection needs no tuning.** Leave `Command Timeout` and PostgreSQL's own timeouts, such
as `statement_timeout`, out of the connection string. The provider sets what it needs on its
sessions; [connection settings](#connection-settings) says what that is and what you may change.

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

**When storage fails.** A successful write has both a committed PostgreSQL transaction and a
published result in memory. The master commits each group of writes, with the outcomes of
their operation IDs, in one transaction sent in one round trip.

If PostgreSQL rejects a group, for example because one of its statements failed, nothing of
the group is stored and its writes get `Unavailable`. The master stays Ready; send the write
again once the cause is fixed. The exception keeps PostgreSQL's error among its inner
exceptions, a `PostgresException`. Its `BatchCommand` holds the failed statement with its
parameters, which can contain your data. Logging the exception as `ILogger` does, through
its `ToString`, leaves `BatchCommand` out, so keep logging exceptions; only code that reads
`BatchCommand`, or a logger that writes out every property of an exception, reaches it.
`Include Error Detail=true` in the connection string puts PostgreSQL's detail, which can
name the values of a row, into the message itself.

If the server cannot be reached, or the connection ends while a commit is under way, the
writes wait and reads go on from what was already published. The master connects again,
checks whether the commit arrived, and then completes each waiting write once. It waits for
the server at most `PersistenceRecoveryTimeout`, 30 seconds by default, counted from the first
failure; a large write it began to send again in that time may take longer, while PostgreSQL
keeps taking it. A longer wait rides out longer outages, and callers wait longer before they
learn of one. A write repeated with `repeatOf`, or forwarded by a child, waits for the server
in the same way before it checks its operation ID.

If the server is still unreachable when that wait ends, a write that may have committed gets
`IndeterminateOutcome`, every other waiting write gets `Unavailable`, and the master becomes
Faulted. Close it and reopen the same store once the server is back. Look the operation ID of
an `IndeterminateOutcome` up after reopening instead of submitting a new write, which could
apply the change twice ([writes and outcomes](writes-and-outcomes.md#when-the-reply-is-lost)).
You need not close a faulted master first for another one to open the store: it releases the
store once its calls to PostgreSQL in progress, a background save of the base among them, end.

**Leadership is checked.** Every `LeadershipCheckInterval`, five seconds by default, the master
checks that it still holds its store, even when nobody writes. If its PostgreSQL session was
ended, for example by an administrator, it takes the store back, unless another master has
taken it in the meantime; then it becomes Faulted, stops answering and writes nothing more. A
shorter interval notices sooner, at the cost of one small query each time. The same check finds
a store that lost a commit the master already acknowledged, as after a failover of PostgreSQL
to an asynchronous standby that had not received it: the master becomes Faulted at its next
write or check and writes nothing more to that store.

**A standby that may be promoted is replicated synchronously.** Name it in PostgreSQL's
`synchronous_standby_names`, so that a commit is confirmed only once the standby has it. A
promotion that lost confirmed commits is a restore, not a restart: writes your callers saw
succeed are gone, and once a master writes there again, a position they kept can name
other data. The cost: while no listed standby confirms, PostgreSQL makes every commit wait,
and your writes wait with it. Listing more than one, as `ANY 1 (standby1, standby2)`, keeps
commits going while one of them is down.

A failed background checkpoint does not affect writes. It is tried again after a pause
that doubles from 100 ms up to `CheckpointAge`, and `CheckpointFailures` in the
[local status](replication.md#checking-local-status) counts the failures in a row.

**How long a call may take.** `PersistenceAttemptTimeout`, five seconds by default, limits how
long a call to PostgreSQL may go without progress once the database is open. A commit or a save
of the base of up to 2 MiB has to finish within it. A larger one may take longer in all, as long
as PostgreSQL keeps taking its data or finishing parts of it; that holds for a single large value
too. Increase the timeout when your network or disk cannot take 2 MiB in that time; the cost is
that a failure is noticed later. The lookup of an outcome has one deadline of that length, its
wait included, and returns `Unknown` when it cannot finish in time. On a network that has gone
silent, ending a call takes longer ([connection settings](#connection-settings)).

## Connection settings

What you may change in the connection string of the provider, and what you may not. The defaults
are safe, and most applications change nothing here.

**When the network goes silent.** Callers can then wait longer than the timeouts above: ending a
call can take up to twice the connection string's `Timeout` more, 30 seconds with its default of
15, plus the lookup of the host name. That holds for an open, a close and a save of the base too.
The lookup depends on the resolver of your system, so use one that is reliable.

- If your callers need an answer sooner, set `Timeout=5`. A server that needs longer than that to
  accept a connection can then not be opened.
- If you do not use GSS (Kerberos) encryption, `GssEncryptionMode=Disable` halves the extra time.
  A server that requires it then refuses the connection.

An open that is cancelled or times out while it connects may keep its socket until `Timeout`
expires. That connection never runs store commands or takes leadership, but rapid retries can
tie up several sockets.

**How soon PostgreSQL notices a lost master.** Each session of the provider sets
`tcp_keepalives_idle` to 5 seconds, `tcp_keepalives_interval` to 2 seconds,
`tcp_keepalives_count` to 3 and `tcp_user_timeout` to 10 seconds. A path that drops then ends the
session in about 11 seconds, and the master takes its store back, or another master opens it. On a
PostgreSQL server that runs on Windows, which has no `tcp_user_timeout` and always sends ten
probes, it takes about 25 seconds. Both are within the default `PersistenceRecoveryTimeout` of 30
seconds.

A value you give in the connection string is kept. Leave these alone unless your network
regularly goes silent for longer than ten seconds and recovers. Then raise them together, for
example `Options=-c tcp_keepalives_idle=15 -c tcp_user_timeout=20000` (seconds, then
milliseconds), and keep the time to notice below `PersistenceRecoveryTimeout`: beyond it, a master
whose path dropped becomes Faulted instead of taking its store back. A longer time also keeps the
store locked longer after a master is lost. On a PostgreSQL server that runs on Linux,
`tcp_user_timeout` takes precedence over the count of probes, so raising the count alone changes
nothing.

**What the provider fixes.** The provider also fixes the settings that could break its work, and
overrides what a role or a database sets, on its own sessions only: `search_path` to `pg_catalog`,
`synchronous_commit` to `on`, `default_transaction_isolation` to `read committed`,
`default_transaction_read_only` to `off`, and `idle_session_timeout`,
`idle_in_transaction_session_timeout`, `statement_timeout` and, on PostgreSQL 17 and later,
`transaction_timeout` to `0`. A server timeout would cancel a write that is still making progress,
or end the session that holds the store. `PersistenceAttemptTimeout` limits the calls instead.

If the connection string, or the `PGOPTIONS` environment variable, sets one of these to another
value, such as `Options=-c statement_timeout=5000` or `Search Path=public`, the open fails with
`InvalidConfiguration`, and the message names the setting. `Command Timeout`, set to any value, is
refused earlier, when you create the provider, with an `ArgumentException` that names it. If your
own queries need `Command Timeout` or one of these settings, give the provider a copy of the
connection string without it.

## Memory

`MemoryLimit` covers what the engine owns: storage, preparing and publishing writes, kept
write outcomes and active connections. It counts whole native segments, including free space,
the reserve, and backing kept for readers or index growth. Your own objects, managed
enumeration workspace and the master's delivery history for children are outside it.

A write that cannot fit fails with `WriteRejected` and `Limit` set to `Memory`. A master keeps
a small reserve for a single delete of one entity, so that you can free memory by deleting; a
batch never takes it. A child keeps one too, for a single delete it forwards to its master,
unless the key is about 64 KB or longer: such a delete is refused for memory on a full child.
When every root slot is in use or worn out and no new one can be addressed, `Limit` is
`RootSlots`.

On a master, a write that a child forwards gets the outcome it would get there: one that
cannot fit beside the stored data fails with `WriteRejected` and `Memory`. While it waits on
the master, for reads to release memory, for room to record its outcome or for the rest of
its body, it waits at most half of the time its call had left under the child's
`SlowPeerTimeout`. After that it fails with `Unavailable`, it is not executed, and the child
stays connected. Send it again once memory is free.

If the master cannot hold the rest of a request's body as it arrives, it stops reading from
that child. The child's later writes, its `GetOperationStatusAsync` lookups and its
acknowledgements of applied changes wait behind that request. A master whose memory is full
also stops at a request that comes behind a delete it is still executing, and waits for the
delete, which can take long while PostgreSQL is away. In both cases the master gives the request
up after half of its own `SlowPeerTimeout` at most, so this request, and any held behind it, may
fail with `Unavailable` sooner than half of its own time. It was not executed: send it again once
memory is free. A lookup given up this way returns `Unknown`. A master that keeps its data only in
memory answers a lookup at once, and a delete sent again with the operation id of one it has
already answered. Another write sent again still needs memory for what it carries, and waits for it
as a new one does.

The master also stops reading from a child while it has no memory for a reply that child has
not taken yet. In any of these pauses it disconnects the child when:

- the child takes its replies too slowly, for about `SlowPeerTimeout` in all;
- the changes the child has not confirmed pass the master's `PendingDeliveryByteLimit`; or
- the oldest of those changes becomes `SlowPeerTimeout` old.

Open a new child to resume. If this repeats, raise the master's `MemoryLimit`.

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
background services that use it. The examples are from the `Program.cs` of a web
application, with these directives at its top:

```csharp
using Moltaro.Lattice;
using Moltaro.Lattice.DependencyInjection;
using Moltaro.Lattice.Schema;
```

```csharp
builder.Services.AddLattice(new LatticeDatabaseOptions
{
    DatabaseName = "directory",
    PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
    Schema = LatticeSchema.Load("directory.schema.bin"),
});

app.MapGet("/users/{id}", (long id, ILatticeDatabase database) =>
    database.Set<User>().Get(id) is { } user ? Results.Ok(user) : Results.NotFound());
```

An application may register any number of databases, masters and children alike, each under
a key of its own, and inject each by its key. The key belongs to the registration in your
application and is often the `DatabaseName` of the database. It is a separate string because
one process may register a master and a child of the same database, under two keys.

By default each database may take half of the memory available to the process, so two that
rely on the default can together take all of it: give each its own `MemoryLimit`.

```csharp
builder.Services.AddLattice("directory", new LatticeDatabaseOptions
{
    DatabaseName = "directory",
    PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
    Schema = LatticeSchema.Load("directory.schema.bin"),
    MemoryLimit = 2L * 1024 * 1024 * 1024,
});
builder.Services.AddLattice("settings", new LatticeDatabaseOptions
{
    DatabaseName = "settings",
    PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
    Schema = LatticeSchema.Load("settings.schema.bin"),
    MemoryLimit = 256L * 1024 * 1024,
});

sealed class Report(
    [FromKeyedServices("directory")] ILatticeDatabase directory,
    [FromKeyedServices("settings")] ILatticeDatabase settings) { }
```

**Stopping takes as long as the close.** The host gives all its services together
`HostOptions.ShutdownTimeout`, 30 seconds by default, to stop. A durable master's close can
take longer, after a bulk import for example ([closing saves the rest](#keeping-data-in-postgresql)).
Past the timeout the host reports the stop as failed and `app.Run()` throws, but the
container's disposal of the database still waits for the whole close, so the process does
not end before it. It ends sooner only if a supervisor kills it: `docker stop` waits 10
seconds by default, and Kubernetes waits `terminationGracePeriodSeconds`, 30 by default.
Nothing is lost then, but the next open replays the journal and takes longer. To let the
close finish, raise the timeout, and the supervisor's grace period with it:

```csharp
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromMinutes(2));
```

Without a container, or to choose the moment yourself, create the database first and open it
later: `LatticeDatabase.Create(options)`, then `await database.OpenAsync()`.

## ASP.NET Core Identity

`Moltaro.Lattice.AspNet.Identity` keeps the users and roles of an ASP.NET Core Identity
application in a Lattice database. Call `AddLatticeStores()` where the Entity Framework stores
would be registered. `UserManager`, `SignInManager` and `RoleManager` work as before.

> **Do not keep real users in it yet.** The package is not published, and the stores have been
> tested only on a `MemoryOnly` master, which loses the users when it closes. A store in
> [PostgreSQL](#keeping-data-in-postgresql) cannot change its schema: you could not add a property
> to your user class later.

Reference the projects `Moltaro.Lattice.AspNet.Identity` and
`Moltaro.Lattice.DependencyInjection`. Besides the directives
[above](#dependency-injection), the example needs these two:

```csharp
using Microsoft.AspNetCore.Identity;
using Moltaro.Lattice.AspNet.Identity;
```

```csharp
var schema = LatticeSchema.Compile(LatticeIdentitySchema.CreateDescriptor<IdentityUser, IdentityRole>());
LatticeIdentitySchema.Validate<IdentityUser, IdentityRole>(schema);

builder.Services.AddLattice(new LatticeDatabaseOptions
{
    DatabaseName = "identity",
    PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
    Schema = schema,
});
builder.Services
    .AddIdentityCore<IdentityUser>()
    .AddRoles<IdentityRole>()
    .AddLatticeStores()
    .AddSignInManager()
    .AddDefaultTokenProviders();
builder.Services
    .AddAuthentication(IdentityConstants.ApplicationScheme)
    .AddIdentityCookies();
```

An application that only manages users can leave out `AddSignInManager`, `AddDefaultTokenProviders`
and the cookies. For a database registered under a key, pass the key: `AddLatticeStores("identity")`.

The database opens when the application starts. To create the first roles, start the
application, create them, and then wait for its end in place of `app.Run()`:

```csharp
await app.StartAsync();
await using (var scope = app.Services.CreateAsyncScope())
{
    var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
    await roles.CreateAsync(new IdentityRole("Administrator"));
}

await app.WaitForShutdownAsync();
```

**The schema stays with the application.** `CreateDescriptor` returns a default declaration.
Use it as it is, or save it as your schema file and add your own fields and entity types. Then
call `LatticeIdentitySchema.Validate` right after you compile it: if the schema lacks or changes
something the stores need, it throws `LatticeException` with `InvalidSchema` and lists every
difference. Without that call the stores find the same mistake at the first request that uses them.

Each settable property that your user class adds needs a [field](schema.md#the-descriptor) or
the mark `[LatticeNotStored]`. `Validate` does not check this: the first use of the class fails
with `BindingFailed` and names the property.

**When a save fails.** A user is saved together with the roles, claims, logins, tokens and passkeys
that were changed for it: all of it is stored, or nothing.

- `DuplicateUserName` in the `IdentityResult`: the name is taken, also when two requests register
  it at the same moment. For e-mail addresses, `RequireUniqueEmail` alone can miss that: declare
  the index `ByNormalizedEmail` unique as well.
- `ConcurrencyFailure`: another request saved the same user first. Read the user again and repeat
  the change on the new copy. If the user is no longer there, it was deleted.
- A passkey whose credential id another user has is thrown as a `LatticeException` with
  `DuplicateKey`, because Identity has no error for it. The passkey stays with that user.
- Any other failure that Identity has no error for is thrown as a `LatticeException` too. After
  `IndeterminateOutcome` or `SynchronizationTimeout` the user may have been stored: look it up
  before you register it again ([when the reply is lost](writes-and-outcomes.md#when-the-reply-is-lost)).

The [Identity sample](../../src/Moltaro.Lattice.Samples/Hosting/IdentitySample.cs) registers a
user, checks a password, and adds a role, an external login and a passkey.
