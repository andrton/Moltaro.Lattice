# Hosting a database

How to keep a master's data in PostgreSQL, choose where it listens for its children, size its
memory, close it, and register it in an application with dependency injection.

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
| `InvalidSchema` | The supplied Lattice schema differs from the stored one. | Supply the saved definition, or none. A store [keeps its schema](schema.md#changing-the-schema-of-a-durable-store). |
| `InvalidConfiguration` | An option breaks its rule, such as a missing `DatabaseName`. | Correct the option. |
| `InvalidConfiguration` | The store does not exist and no Lattice schema was supplied. | Supply the schema to create the store, or correct the schema name of the provider. |
| `InvalidConfiguration` | The store was created under another `DatabaseName`. | Correct the schema name of the provider or `DatabaseName`, as above. |
| `InvalidConfiguration` or `Unavailable` | The master cannot listen at its `ListenUri`; the message says so. | See [where a master listens](#where-a-master-listens). |
| `InvalidConfiguration` | The connection string, or the `PGOPTIONS` environment variable, sets a server setting the provider fixes. | Remove the setting there ([connection settings](#connection-settings)). |
| `Unavailable` | Another master holds the store. | If that is the replacement you started, leave it running. Otherwise stop it first. If it is gone already, because its machine was lost for example, try again as [described below](#when-an-open-says-that-another-master-owns-the-store). |
| `Unavailable` | The open did not finish within `OpenTimeout`; the message names that time. PostgreSQL stopped answering, or the database needs longer. | Check that PostgreSQL answers, then open again. If the open runs out of time again, raise `OpenTimeout`. |
| `Unavailable` | The database does not fit into `MemoryLimit`; the message speaks of the available memory. | Raise `MemoryLimit` ([memory](#memory)). |
| `Unavailable` | PostgreSQL did not confirm a commit: a synchronous standby may be away. The inner exception can be the one that says so. | See [when the standby is away](#when-the-standby-is-away). |
| `Unavailable` | The server is a standby that is not promoted. | Name every server in the connection string and ask for the primary, as described [below](#promoting-the-standby). Only if the primary is lost, promote the standby, in the order given there. |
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

One fault of encrypted connections is known: if the connection stalls while the master sends much
data, the driver may not let go of it for a long time, or never. Your writes, the background saves, an
open and a close do not wait for that. They end in time: an open at its `OpenTimeout`, a write
[as in an outage](#when-postgresql-cannot-be-reached), a background save when `PersistenceAttemptTimeout`
passes without progress, a close as [Closing](#closing) says. Only the memory of the write or the save that
stalled stays in use until the driver lets go: about 16 minutes on Linux if the network is silent, in
other cases perhaps until the process ends. No confirmed write is lost. Keep the encryption on all the
same. Without it anyone on the way can read your data, and nothing proves that the server is yours.

**One master per store.** Leadership is a lock held by the master's PostgreSQL session. If
that session ends while the master lives, the master takes the lock again on a new session
unless another master took the store meanwhile. Stop the old master before starting its
replacement. One that still runs, for example because only its network path dropped, can go on
answering with [old data for a while](#when-postgresql-cannot-be-reached).

**Connect directly to PostgreSQL**, without a connection pooler, a TCP proxy, a load balancer or a
sidecar in between. A pooler that lends connections per transaction cannot keep the lock. Anything
else that accepts data on behalf of PostgreSQL can hide that PostgreSQL is gone: a large write then
seems to make progress, and a master that was replaced can go on answering with old data for minutes
instead of seconds.

When the master's process ends, its connection closes and the store is free almost at once.
When its machine stops or the network path drops, PostgreSQL needs about 11 seconds to notice.
Until then a replacement's open fails with `Unavailable`, saying that another master owns the
store: [try again](#when-an-open-says-that-another-master-owns-the-store).

**The connection needs no tuning.** Leave `Command Timeout` and PostgreSQL's own timeouts, such
as `statement_timeout`, out of the connection string. The provider sets what it needs on its
sessions; [connection settings](#connection-settings) says what that is and what you may change.

**Opening takes time.** Before it serves requests, the master loads its saved base, replays the
journal written after it and builds the indexes. `OpenTimeout`, 30 seconds by default,
includes all of that; increase it when a larger database needs more time, at the cost of
reporting a failed open later. When the time is up, the open stops waiting for PostgreSQL at once.
Only work that the master does by itself, above all the building of the indexes, is finished first,
so the open of a large database can end a little later.

**The saved base.** In the background the master saves the entities that changed into the
base and then removes the journal the base covers. It starts once 64 MiB of journal has been
written since the last save (`CheckpointJournalBytes`) or five seconds after the first change
that is not saved yet (`CheckpointAge`). Lower either to shorten a reopen after a crash
during heavy writes, at the cost of more writing to PostgreSQL. A save that fails is tried
again later. It loses nothing and never stops the master.

After a network fault a save can stay stuck in the database driver. While two are stuck, the
master starts no new one: `CheckpointFailures` goes on counting and the journal grows. If writes
succeed again and the count still grows after a few minutes, close the master and open the store
again. No confirmed write is lost. The open then replays the longer journal; if it does not finish
within `OpenTimeout`, raise that.

**Closing saves the rest.** A durable master's close first saves the entities that changed
since its last background save, so that the next open loads the saved base and replays no
journal. That makes the close as long as writing them to PostgreSQL takes: little after
ordinary use, longer after a bulk import that wrote faster than the background save could
follow. Cancelling the `CloseAsync` token stops only your wait, not the save. If the save
fails, or the process ends before it finished, nothing is lost: the next open replays the
journal instead. If PostgreSQL does not answer at the close, the master leaves that save out, and
the next open takes longer. [Closing](#closing) says how long such a close takes and what its
exception means.

**When PostgreSQL rejects a write.** A successful write has both a committed PostgreSQL transaction and a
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

**Leadership is checked.** Every `LeadershipCheckInterval`, five seconds by default, the master
checks that it still holds its store, even when nobody writes. If its PostgreSQL session was
ended, for example by an administrator, it takes the store back, unless another master has
taken it in the meantime; then it becomes Faulted, stops answering and writes nothing more. A
shorter interval notices sooner, at the cost of one small query each time. The same check finds
a store that lost something the master already saw confirmed, an acknowledged write or a save of
its own in the background, as after a failover of PostgreSQL to an asynchronous standby that had
not received it: the master becomes Faulted at its next write or check and writes nothing more to
that store.

A failed background checkpoint does not affect writes. It is tried again after a pause
that doubles from 100 ms up to `CheckpointAge`, and `CheckpointFailures` in the
[local status](replication.md#checking-local-status) counts the failures in a row.

**Do not lock the tables of the store while a master runs.** `VACUUM FULL`, `CLUSTER` or anything else that locks them
for longer than `PersistenceRecoveryTimeout`, 30 seconds by default, can stop the master although PostgreSQL is
healthy, also a master that nobody writes to. It becomes Faulted, a write under way can end with
`IndeterminateOutcome`, and you have to open the store again. Close the master before such a command and open it afterwards. A plain `VACUUM` is
fine.

**A standby that may be promoted is replicated synchronously.** By default PostgreSQL confirms
a commit before a standby has it. If the server then fails and the standby takes over, the last
writes your callers saw succeed are gone. To prevent that, name the standby in PostgreSQL's
`synchronous_standby_names`: a commit is then confirmed only once the standby has it.

The cost: while no listed standby confirms, no write succeeds. Listing two, as
`ANY 1 (standby1, standby2)`, keeps commits going while one of them is down. A commit is then
certain to be on only one of the two, so promote the one that has received more:
`pg_last_wal_receive_lsn()` on each of them tells. Before you stop the only standby on purpose, for
maintenance, take it out of the list as described below.

### When PostgreSQL cannot be reached

**What to do first.** Read `State` on the master.

- **`Ready`:** leave it open: it connects again by itself. Only if you started another master, close this one.
  Reads go on and writes wait. With the `Reason` `StoreNotConfirming`, PostgreSQL answers and does not
  confirm: see [when the standby is away](#when-the-standby-is-away).
- **`Faulted`:** close it at once. By default that takes at most about 40 seconds ([Closing](#closing)); if it
  takes much longer, end the process. If another master has taken the store, leave that one running and do
  not open the store here again. Otherwise open it again once the server is back.

If the server is lost for good and you have a standby, [promote it](#promoting-the-standby). No confirmed write
is lost by waiting or by closing. What to do with the writes that failed is
[below](#writes-that-failed-in-an-outage).

**What the master does meanwhile.** If PostgreSQL cannot be reached, or the connection ends while a
commit is under way, the writes wait and reads go on from what was already published. The master connects again,
checks whether the commit arrived, and then completes each waiting write once. It waits for
the server at most `PersistenceRecoveryTimeout`, 30 seconds by default. That wait begins when the
connection fails. On a network gone silent it begins five seconds (`PersistenceAttemptTimeout`)
after the commit last made progress. A write repeated with its operation ID (`repeatOf`), or forwarded
by a child, waits for the server in the same way before it checks its operation ID.

On a network gone silent, these times follow:

| What happens | By default | Made up of |
| --- | --- | --- |
| A write has its outcome | within about 35 seconds, or 40 if the master sent it again just before its wait ended | `PersistenceAttemptTimeout` and `PersistenceRecoveryTimeout`, and one more attempt if it was sent again |
| A master that was replaced stops answering | within about 40 seconds of the last answer of PostgreSQL | `LeadershipCheckInterval` and the two above |
| The same, if [a standby was away](#when-the-standby-is-away) when the network went silent | within about 45 seconds | the same and one more attempt |

A large write can take longer, while PostgreSQL or the network still takes some of it, and puts off the
other two with it. A longer `PersistenceRecoveryTimeout` rides out longer outages. Callers then wait longer
before they learn of one, and a master that was replaced can answer with old data for longer.

If the network comes back only briefly, the master may not notice it. By default that is a return of less than
about six seconds: `PersistenceAttemptTimeout` and a pause of a second. Two outages with less than that between
them can count as one. The 30 seconds then go on over both, and the master can become Faulted although neither
lasted that long. If your network does this again and again, raise `PersistenceRecoveryTimeout`.

If the server is still unreachable when that wait ends, a write that may have committed gets
`IndeterminateOutcome`, every other waiting write gets `Unavailable`, and the master becomes
Faulted: it has stopped, answers nothing more and has to be opened again. Let a health check look at
`State`. A Faulted master does not recover by itself and holds its memory until you close it. One that you
registered with `AddLattice` is only opened again when the application restarts. If you started a replacement
elsewhere, stop this application instead: an instance that keeps trying to open the store can take it from the
replacement.

The children of a Faulted master are usually told at once, as when it closes. They then report `Disconnected`
with the reason `MasterClosed`. A child that reads slowly or has lost its connection [learns of it
later](advisory-locks.md#waiting-and-loss), and can report `ConnectionLost` or `MasterTimeout` instead.

The children go on answering reads from the data they have, which can be old, and
[connect by themselves](replication.md#when-a-child-falls-behind-or-disconnects) to the next master at their
address. If that one listens at another address, close these children and open new ones with that address.
Until you do, they go on answering from the old data. A child that was loading the database in its first open
fails with `Unavailable`: open a new one, as after a close of the master.

If you started a replacement while the old master still ran, the old one does not know that another master
has taken the store. Until the time in the table its answers and those of its children can be old, although
the children report `Connected`, and both masters can grant the same
[advisory lock](advisory-locks.md#waiting-and-loss).

Another master can open the store even before you have closed the Faulted one, which releases it by
itself. If a background save is in progress, it first gives that up, which takes up to
`PersistenceAttemptTimeout`. A connection that the network cut is released by PostgreSQL itself, when
it notices ([connection settings](#connection-settings)).

On the same machine, the new master can also listen at the address of the Faulted one. The address is usually
free at once, and by default at most 30 seconds (`SlowPeerTimeout`) after the fault. Until then the open fails
with `InvalidConfiguration`, because the port is in use: try again, or wait until the close of the Faulted one
has completed.

#### Writes that failed in an outage

Once a master has the store again, this one or the replacement, send a write that ended with
`IndeterminateOutcome` there again with `repeatOf`: the same request with its ID, never as a new write,
which could apply the change twice ([writes and outcomes](writes-and-outcomes.md#when-the-reply-is-lost)).
You get the outcome of the first call if PostgreSQL has the write, and otherwise the write runs now, once.
If your application has to restart, save the ID and the request first. If you made the write under an
advisory lock, do as [after the loss of a lock](advisory-locks.md#after-the-loss-of-a-lock) instead. Do it
soon, and within `OperationRetention`, 15 minutes after the write by default: later the ID
[has expired](writes-and-outcomes.md#how-long-outcomes-are-kept), and only your data show whether the
change is there. A write that got `Unavailable` never executed: submit it again as a new write, unless it
was [itself a repeat or its ID was repeated elsewhere](writes-and-outcomes.md#when-a-write-is-unavailable).

### When an open says that another master owns the store

1. If you started a replacement, or your environment started the application elsewhere, that one is the
   master now: leave it running and do not open the store here.
2. Otherwise try again for about half a minute. PostgreSQL may not have noticed yet that an old connection
   is gone.
3. If the error stays, end the process of every earlier master of this store, a Faulted one too, and try again.
4. If no other master runs and the error still stays, PostgreSQL may be keeping the session of a master that
   ended while it waited for a synchronous standby. Bring the standby back, or take it out of the list, as
   described [below](#when-the-standby-is-away).

### When the standby is away

Writes wait and reads go on. If the standby comes back within `PersistenceRecoveryTimeout`, 30 seconds by
default, the waiting writes complete and you have nothing to do. If it stays away longer, no write succeeds,
but the master stays `Ready` and serves reads for as long as the server it writes to answers.

**How you notice it.** On the master, `GetLocalStatus()` gives the `State` `Ready` with the `Reason`
`StoreNotConfirming` until PostgreSQL confirms again. An idle master notices within about a minute that the
standby is away, because a durable master writes to its store once a minute by itself. The exception of a refused
write says that the store answers and does not confirm, and its inner exception says what PostgreSQL answered
last. To see whether the standby is the cause, ask the primary as an administrator:

```sql
SELECT application_name, state, sync_state FROM pg_stat_replication
```

When no row has the `sync_state` `sync` or `quorum`, no standby confirms. Just after a loss of power or
network the row can still be there for about a minute. If a standby does confirm, the inner exception names the
cause: PostgreSQL refused the commit, as on a full disk, another session holds the store, or an instance is
opening it.

**What to do.** Do not close, restart or deploy the master meanwhile, because no open succeeds. Stop an instance
that keeps trying to open the store, too: if it is still trying when the standby returns, it can become the new
master, and the running one becomes Faulted. Do one of these. A master that is `Ready` then goes on by itself:

- Bring the standby back.
- Take it out of `synchronous_standby_names` and reload the configuration of PostgreSQL. This is a
  decision: from then on your writes are on one server alone, and promoting this standby would lose them.
  Put it back once `pg_stat_replication` shows its `state` as `streaming`; earlier, writes would wait
  until it has caught up. It is safe to promote again once its `sync_state` is `sync` or `quorum` and a
  write begun after that has succeeded.

**What a failed write means.** Until the standby is back, each write waits for up to
[about 35 seconds](#when-postgresql-cannot-be-reached) by default, often less, and ends with one of two errors:

- **`Unavailable`**: this call was not executed and will not be. Send it again once the standby is back, as a new
  write. Only if it was itself a repeat with `repeatOf`, or
  [its ID was repeated elsewhere](writes-and-outcomes.md#when-a-write-is-unavailable), the other call may have
  run: send it with the same ID again.
- **`IndeterminateOutcome`**: the write had been sent, and PostgreSQL may have it. The master finds out once
  the standby is back. If PostgreSQL has the write, it then appears, also on the children, before any later
  write; if not, it never will. Until then a repeat with `repeatOf` only waits.

Once the standby is back, send a write that ended with `IndeterminateOutcome` again with `repeatOf`, never as a
new write, and in time. How, and what to do with a write under an advisory lock, is
[described above](#writes-that-failed-in-an-outage). If you must know the outcome of every write over an
absence longer than `OperationRetention`, open the master with a longer one beforehand, up to one day.

**A write through a child.** A child waits for the answer to its write for its own `SlowPeerTimeout`, 30
seconds by default, which is less than the [35 to 40 seconds](#when-postgresql-cannot-be-reached) its master can take.
So while the standby is away, the child can give up first: the caller gets `IndeterminateOutcome`, and the
child disconnects. It connects again by itself, serves reads all the time and does not load the database again,
but it has lost
[its advisory locks](advisory-locks.md#while-postgresql-does-not-confirm). To have it wait for the answer
of its master, give the child a `SlowPeerTimeout` longer than the `PersistenceRecoveryTimeout` and twice the
`PersistenceAttemptTimeout` of its master together: 45 seconds with the defaults. The cost is that it notices a
stalled write that much later.

### Promoting the standby

**Let the master find the promoted standby.** Name every server that may lead in the connection
string and ask for the primary: `Host=db1,db2;Target Session Attributes=primary;Timeout=3`. After
the promotion the master goes on there by itself, if it lost nothing and the promotion comes within
`PersistenceRecoveryTimeout`. The driver accepts `Target Session Attributes=primary` for several hosts only. If
one address follows the primary instead, as a virtual IP address or a DNS name does, name that address alone. A
proxy or a load balancer [is not meant](#keeping-data-in-postgresql).

Keep both settings. Without `Target Session Attributes=primary` the driver takes the first server that answers,
and can stay with a standby while another server leads. With a longer `Timeout` a server that goes silent, as
after a power loss, keeps the master from the promoted one: the driver has to give up on the silent server and
try the next before `PersistenceAttemptTimeout`, five seconds by default, ends the attempt.

**When the first server is lost,** promote the standby in the order below. But if you had taken the standby
out and it is not safe to promote again, [as said above](#when-the-standby-is-away), bring the first server back
instead: the standby lacks writes that your callers saw succeed.

1. Make sure that the old server is off and does not start by itself, for example when the power
   returns.
2. On the standby, empty `synchronous_standby_names` with `ALTER SYSTEM` and reload the configuration,
   unless a standby that it names follows it. A base backup, from which a standby is made, copies the
   settings in the data directory too, this one included. The promoted server would then wait for a
   standby that nobody runs: it would confirm no write, and no master could lead there.
3. Promote it. If one address follows the primary, move that address now, not earlier: a server that is not
   promoted yet refuses the master. A master that is still Ready goes on by itself, if its connection string
   leads to the promoted server. Close one that is Faulted, and open it again. If you open a master elsewhere
   instead, close the old one first, or right after: see "An old master beside a promoted server" below.
4. Rebuild the old server as a standby of the new one before it runs again.
5. Once `pg_stat_replication` on the new primary shows the rebuilt server as `streaming`, name it in
   `synchronous_standby_names` there, with `ALTER SYSTEM` as in step 2, and reload the configuration.
   Until its `sync_state` is `sync` or `quorum`, your writes are on one server alone.

If the old server is started as it was, beside the promoted one, it still calls itself the primary. The master
of the promoted server can meet it when it has to connect again. It then serves reads and confirms no write, as
while a standby is away: stop the old server, and the master goes on with the promoted one.

**An old master beside a promoted server.** Suppose the standby was promoted and another master works
there, while the old master still reaches only the old server. To the old master this looks as if its standby
were away: it stays `Ready` with the reason `StoreNotConfirming`. As long as the old server waits for a standby,
it confirms no write, so nothing is lost. But the old master and its children serve old data until you close it.
If your application must not serve such reads, take the node of the master and those of its children out of
service while the master reports this reason. A child does not report it.

**Known limit:** without a standby that it has to wait for, nothing keeps a master off such an old primary, and
one that is still connected there goes on confirming writes, which the promoted server never gets. A master that
opens the store there gets it without the writes made since the promotion. One that connects again can go on there
too, when both servers have counted as many writes. No error says so. If it happened, stop the old server, then
close the master and open it again. What was written on the old server meanwhile is only there: save what you need
of it before you rebuild that server.

If a failover lost writes all the same, nothing brings them back. Close the master and open it
again. The children come back by themselves: one that still holds the lost writes
[loads the database again](replication.md#when-a-child-loads-again), and one that holds none of
them goes on from where it was if nobody wrote before it was back. A wait for the position of
a lost write then fails instead of returning other data
([reading your own writes](reading.md#reading-your-own-writes)); positions from before the loss
stay valid. Read what the database holds now, and decide whether to make the writes again.

### How long a call may take

`PersistenceAttemptTimeout`, five seconds by default, limits how
long a call to PostgreSQL may go without progress once the database is open. A commit or a save
of the base of up to 2 MiB has to finish within it. A larger one may take longer in all, as long
as PostgreSQL keeps taking its data or finishing parts of it; that holds for a single large value
too. Increase the timeout when your network or disk cannot take 2 MiB in that time, about
3.4 Mbit/s with the default; the cost is that a failure is noticed later. The lookup of an outcome
has one deadline of that length, its wait included, and returns `Unknown` when it cannot finish in
time. An open has its `OpenTimeout` instead, also on a network that has gone silent.

**Known limit: a very slow network.** This concerns you if your network to PostgreSQL is slower than
about 3.4 Mbit/s with the default timeouts. Small writes work there. But do not count on a write that
takes longer to send than `PersistenceAttemptTimeout`. One of up to 2 MiB can still succeed late. A
larger one goes in parts of that size, and each of them is too slow. Writes made at the same moment go
to PostgreSQL together and count as one.

The master tries such a write again until `PersistenceRecoveryTimeout` has passed. Then its caller gets
`IndeterminateOutcome` and the master becomes Faulted, although PostgreSQL works. Other waiting writes
end as [when PostgreSQL cannot be reached](#when-postgresql-cannot-be-reached), and no confirmed write is lost.

Close the master and open the store again with a longer `PersistenceAttemptTimeout`. If the open says that
another master owns the store, the rest of the old write may still be arriving: try again later. Set the
timeout to the time your network needs for 4 MiB, since a background save can run beside a write, and a
margin: 40 seconds at 1 Mbit/s, where both took 33 in our measurement. Better set it before you see a failure.

A background save of the base can fail for the same reason, even if all your writes are small. The
master stays Ready, but `CheckpointFailures` goes on counting and the journal grows. The longer timeout
helps here too.

## Connection settings

What you may change in the connection string of the provider, and what you may not. The defaults
are safe, and most applications change nothing here.

**When the network goes silent.** Writes, reads, background saves, an open and a close keep the times
above, and you need to set nothing for it. If an open was cancelled or ran out of time, the next one can
say that another master owns the store, because PostgreSQL has not noticed yet that the old connection is
gone: [try again for about half a minute](#when-an-open-says-that-another-master-owns-the-store).

The driver may keep the socket of a call that was ended for up to twice the connection string's
`Timeout`, 30 seconds with its default of 15, and the lookup of the host name. Over an encrypted connection
whose data stalled on its way it can take [much longer](#keeping-data-in-postgresql). Nothing waits for it, but
an application that opens again and again meanwhile can tie up several sockets. If that matters to you,
shorten the time:

- Set `Timeout=5` for a connection string that names one server. One that names several needs
  `Timeout=3` in any case, so that the master [finds the promoted standby](#promoting-the-standby). A
  server that needs longer than that to accept a connection can then not be opened.
- If you do not use GSS (Kerberos) encryption, `GssEncryptionMode=Disable` halves it. A server that
  requires it then refuses the connection.

**How soon PostgreSQL notices a lost master.** Each session of the provider sets
`tcp_keepalives_idle` to 5 seconds, `tcp_keepalives_interval` to 2 seconds,
`tcp_keepalives_count` to 3 and `tcp_user_timeout` to 10 seconds. A path that drops then ends the
session in about 11 seconds, and another master can open the store. On a
PostgreSQL server that runs on Windows, which has no `tcp_user_timeout` and always sends ten
probes, it takes about 25 seconds. The master itself waits for this only when the path dropped in the middle
of a write. Otherwise it ends its old session when it connects again, if its role may (see below).

This needs a [direct connection](#keeping-data-in-postgresql). A proxy or a pooler in between can keep its own
connection to PostgreSQL alive. Then nobody ends a session that waits for the rest of a large write, and the
master becomes Faulted.

A value you give in the connection string is kept. Leave these alone unless your network
regularly goes silent for longer than ten seconds and recovers. Then raise them together, for
example `Options=-c tcp_keepalives_idle=15 -c tcp_user_timeout=20000` (seconds, then
milliseconds). PostgreSQL then notices after about 20 seconds, on Windows after 35, and no other master can
open the store before. A master that waits for this longer than `PersistenceRecoveryTimeout`, 30 seconds by
default, becomes Faulted: with PostgreSQL on Windows, raise that too, for example to 45 seconds. On Linux
`tcp_user_timeout` takes precedence over the count of probes, so raising the count alone changes nothing.

**When the login role switches to another one,** as after `ALTER ROLE app SET role = 'owner'`, give
that other role two rights: `GRANT pg_read_all_stats, pg_signal_backend TO owner`. A lost connection
can leave a session on the server that still holds the store. The master ends that session when it
connects again, or once no part of a write can arrive there any more. Without the rights it stays `Ready`
and waits until the server ends the session: for the times above after a path dropped, while a synchronous
standby is away until that standby is back or taken out, and after PostgreSQL refused a large write on
[a very slow network](#how-long-a-call-may-take) until it has received the rest, up to 4 MiB on Linux. An
open says meanwhile that another master owns the store.

**When PostgreSQL is far away.** Skip this unless `ping` from the master's machine to PostgreSQL shows
several milliseconds or more, and your application writes tens of MiB per second for minutes at a time.
No commit and no read waits for a background save of the [base](#keeping-data-in-postgresql), but over
a distance the saves can fall behind such writing: at 10 ms we measured 40 to 50 MiB/s. The journal then
grows, and a close, or an open after a crash, takes longer. No confirmed write is lost.

What limits a save is its send buffer: how much data may be on its way before the other side confirms
it. The provider asks for 512 KiB for the saves and leaves the commits to the system. To make the saves
faster, reopen the master after each step and compare how long a close takes right after heavy writing:

1. On Linux, run `sysctl net.core.wmem_max` on the master's machine, for a container on its host. Linux
   cuts a buffer that a program asks for to this value and reports nothing. If it is below 524288, often
   212992, even the default is cut: in our measurement at 10 ms a save then took nearly twice the time.
   Raise it to 4194304, which also prepares step 2.
2. If that is not enough, add `Socket Send Buffer Size=4194304`, in bytes, to the connection string. In
   our measurement at 10 ms a save then took a little over half the time. Do this only if both hold:
   - On Linux, `net.core.wmem_max` is at least 4194304. The size applies to the commits too, and one
     that is cut slows large commits, whose buffer Linux otherwise grows up to 4 MiB by itself: at 10 ms
     and 212992 a commit of 12 MiB took four times as long.
   - The network has plenty of bandwidth. On a slow one, by calculation below about 14 Mbit/s with the
     default timeouts, a save can fail each time it is tried: no confirmed write is lost, but the journal
     grows. If `CheckpointFailures` in the [local status](replication.md#checking-local-status) goes on
     counting, remove the setting.

**What the provider fixes.** The provider also fixes the settings that could break its work, and
overrides what a role or a database sets, on its own sessions only: `search_path` to `pg_catalog`,
`synchronous_commit` to `on`, `default_transaction_isolation` to `read committed`,
`default_transaction_read_only` to `off`, and `idle_session_timeout`,
`idle_in_transaction_session_timeout`, `statement_timeout` and, on PostgreSQL 17 and later,
`transaction_timeout` to `0`. A server timeout would cancel a write that is still making progress,
or end the session that holds the store. `PersistenceAttemptTimeout` limits the calls instead.
`client_min_messages` is fixed to `warning`: PostgreSQL says by a warning, and in no other way, that
it stopped waiting for a standby and that a commit is on one server alone.

If the connection string, or the `PGOPTIONS` environment variable, sets one of these to another
value, such as `Options=-c statement_timeout=5000` or `Search Path=public`, the open fails with
`InvalidConfiguration`, and the message names the setting. `Command Timeout`, set to any value, is
refused earlier, when you create the provider, with an `ArgumentException` that names it. If your
own queries need `Command Timeout` or one of these settings, give the provider a copy of the
connection string without it.

## Where a master listens

Suppose the database `orders` has its master on the machine `orders-master`, and two web servers
each hold a child of it. The children have to find the master, so it gets an address to listen at,
`ListenUri`, and each child gets that address as its `MasterUri`:

```csharp
// In the options of the master, on orders-master:
ListenUri = new Uri("lattice://orders-master:7400"),

// In the options of the child, on each web server:
MasterUri = new Uri("lattice://orders-master:7400"),
```

A master without `ListenUri` opens no port and has no children.

**What to give.** The host in `ListenUri` decides where the port is open. The master looks a name up
on its own machine:

| Host in `ListenUri` | Where the master listens | What to give the children |
| --- | --- | --- |
| A name, such as `orders-master` | At every address of its machine that the name resolves to there | The same address |
| `localhost` | On its own machine only; in a container, inside that container only | The same address, for children on that machine |
| An IP address, such as `10.0.0.5` | At that address alone | The same address, or a name that resolves to it |
| `0.0.0.0` | At every IPv4 address of its machine | The name or an address of the master's machine |
| `[::]` | At every address of its machine, IPv4 and IPv6 | The name or an address of the master's machine |

**In a container.** Give `0.0.0.0`, and give the children the name by which they reach the
container, such as its service name. That name may belong to a load balancer or a gateway in front
of the container, as a Kubernetes service or the public name of a cloud machine does. The master's
machine does not have that address, so the same name in `ListenUri` would fail the open.

**The port has no authentication.** Whoever reaches it can load the whole database and write to it.
A name, `0.0.0.0` and `[::]` open it at every address they stand for, a public one included. The
machine's own host name can stand for all of its addresses, even if DNS lists only a private one. To
listen at one address alone, such as that of your private network, give that IP address. Publishing
a container's port, as `docker run -p` does, opens it on the host as well.
[Security of the replication port](replication.md#security-of-the-replication-port) says what else
to protect.

**When the master cannot listen.** Its open fails if it cannot listen at one of the addresses, and
the message gives the address or the name, and the reason:

| Error on open | Cause | What to do |
| --- | --- | --- |
| `InvalidConfiguration` | The port is in use at one of the addresses, or the system does not permit it. | Stop the other program, or choose another port or address. |
| `InvalidConfiguration` | The machine has none of the addresses of the name. | Correct the entry in DNS or in the hosts file. If the name belongs to a service or a gateway, give `0.0.0.0`. |
| `InvalidConfiguration` | The system could not resolve the name: it is unknown, or the name server did not answer. | Correct the name, or check the machine's name server and open again. |
| `Unavailable` | The name was not resolved within `OpenTimeout`, 30 seconds by default. | Check the machine's name server, or give an IP address, which needs no lookup. |

Only an address that the machine does not have is left out, such as an old entry in DNS, and only
while the machine has another address of the name.

<a id="when-a-child-cannot-reach-its-master"></a>
**When the master is open and a child cannot reach it.** The child tries again and again, and its open
fails with `Unavailable` after its `OpenTimeout`. The message says how the last attempt that failed
ended. Your code finds the same in `InnerException`. It is usually a `SocketException`, whose
`SocketErrorCode` tells the cause:

| `InnerException` | Cause | What to do |
| --- | --- | --- |
| `ConnectionRefused` | Nothing listens at that address and port, or a firewall rejects the connection. | Check that the master is open, the port in `MasterUri`, the address at which the master listens, as described below, and the firewall. |
| `HostNotFound` or `TryAgain` | The child's machine could not resolve the name. | Correct the name, or check the machine's name server. |
| `HostUnreachable` or `NetworkUnreachable` | The network knows no way from the child's machine to that address. | Check the address, and the network between the two machines. |
| `TimedOut`, or no `InnerException` | No answer came: from the master's machine, or from the name server that was asked for its address. | Check the firewall between the two machines and the name server of the child's machine. An IP address needs no lookup. |
| `ConnectionReset`, or an `IOException` that says "The peer ended the connection." | Something took the connection and ended it without an answer: another program or a proxy at that port, a master of a very different version of Lattice, or a master that loads as many children as it may and has a shorter `OpenTimeout` than the child. | Check the port, and compare the versions of Lattice on both nodes. For a busy master see its [delivery settings](replication.md#delivery-settings-on-the-master). |
| A `TimeoutException`, which is not `TimedOut` | Something took the connection and then said nothing: another program, or a master that loads as many children as it may. | Check the port. For a busy master see its [delivery settings](replication.md#delivery-settings-on-the-master). |
| `AddressAlreadyInUse` or `NoBufferSpaceAvailable` | Windows on the child's own machine had no port left for the connection. | Find the program there that opens and ends very many connections. Windows remembers each for up to two minutes. A child that was open comes back by itself after that; if its first open failed, open a new one. |

If a name has several addresses, the error is the one of the last address tried.

To see at which address the master listens, look its name up on the master's machine. On some Linux
systems `/etc/hosts` gives `127.0.1.1` for the machine's full name, such as
`orders-master.example.com`. The master then listens where no other machine reaches it: give it its IP
address or `0.0.0.0` instead.

**A port the system chooses.** With port 0 the system chooses a free port, which suits a test. The
open master reports it in `master.ListenUri`, with the host you gave:

```csharp
await using var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
{
    DatabaseName = "orders",
    PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
    Schema = schema,
    ListenUri = new Uri("lattice://localhost:0"),
});

Console.WriteLine(master.ListenUri); // For example lattice://localhost:52814/
```

Give that address to the children. With `0.0.0.0` or `[::]` it names no machine, so take only the
port from it, and the host from the last column of the table.

**Connections that say nothing.** A port scanner, or a client that connects and never speaks, does
not hold its place for long. A child introduces itself as soon as it is connected; the master closes
a connection that has not done so within a third of its `SlowPeerTimeout`, 10 seconds by default.
Children connect and open meanwhile. Most applications need nothing more.

On Linux, every open file and connection of a process takes a file descriptor, and the system limits
how many it may have. If a client that connects over and over can reach the port, check that the
limit is at least 65,536: it is the second number of the line `Max open files` in
`/proc/<pid>/limits`, with the process ID of your application. In a measurement, one such client held
almost 20,000 connections at once, and several hold more. If your limit is higher, leave it. If it is
lower, raise it where the process is started: with `LimitNOFILE=65536` in the unit of a systemd
service, or, for a container, in a Compose file for example:

```yaml
services:
  orders-master:
    ulimits:
      nofile:
        soft: 65536
        hard: 65536
```

If descriptors run short all the same, the master keeps the last quarter of them free of connections
that say nothing, by accepting new ones one at a time. A child then waits its turn, and its open
fails with `Unavailable` if that takes longer than its `OpenTimeout`. Keep the client away from the
port, then open a new child.

This does not cover:

- **The other ports of your application.** Their connections take descriptors of the same process. Any
  .NET process that has none left ends, with "Out of memory." although memory may be free.
- **A client that knows the protocol.** It can introduce itself and stay, as a child does. The master
  authenticates nobody, so its port belongs in a
  [private network](replication.md#security-of-the-replication-port).

## Memory

`MemoryLimit` covers what the engine owns: storage, preparing and publishing writes, kept
write outcomes and active connections. It counts whole native segments, including free space,
the reserve, and backing kept for readers or index growth. Your own objects, managed
enumeration workspace and the master's delivery history for children are outside it.

A write that cannot fit fails with `WriteRejected` and `Limit` set to `Memory`. A master keeps
a small reserve for a single delete of one entity, so that you can free memory by deleting; a
batch never takes it. With an [index over the members of a
collection](reading.md#one-of-several-values-an-entity-has) this reserve grows with the most members
one entity has, and becomes smaller only when you open the database again. A child keeps one too, for a single delete it forwards to its master,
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

- the child takes its replies too slowly, for about `SlowPeerTimeout` in all; or
- the changes the child has not confirmed pass the master's `PendingDeliveryByteLimit`. Their age
  does not count during such a pause.

The child connects again by itself. When the master kept too little for it, it
[loads the database again](replication.md#when-a-child-loads-again). If this
repeats, raise the master's `MemoryLimit`.

After a network fault the memory in use can stay higher. A write or a save that is stuck in the
database driver keeps what it was sending, even after the close, until the driver lets go: after about
16 minutes on Linux if the network is silent, in other cases perhaps only when the process ends. If you
need that memory sooner, restart the process.

Opening a database can need more memory than writing its data did. An open builds the indexes again, one after
another, and sorts the entries of one of them beside the data: at least 24 bytes for each entity, or for each
member in an index over a collection. If the memory does not suffice, the open fails with `Unavailable`. The message of
a master says that it cannot open the catalog within its available memory, that of a child names what it cannot hold.
Raise `MemoryLimit` and open again.

See the [memory limit sample](../../src/Moltaro.Lattice.Samples/Limits/MemoryLimitSample.cs).

## Closing

Await `CloseAsync`. Once an instance reports `Closed` it admits no
new reads or writes: a new asynchronous operation reports `ObjectDisposedException` through
its task, including operations through sets obtained earlier and commits of prepared updates
or batches. When `CloseAsync` completes successfully the instance has released its native
memory.

If `CloseAsync` of a durable master throws `LatticeException` with `Unavailable`, PostgreSQL did not
confirm that it freed the store, for example because the network was down: nothing is lost and the
instance is closed, so log the exception and go on. If you open the store again at once, the open can
say that another master owns it, also after a close that did not throw:
[try again for about half a minute](#when-an-open-says-that-another-master-owns-the-store).

**How long a close takes.** While PostgreSQL answers, as long as the last save takes: little after
ordinary use, longer after a bulk import. If PostgreSQL does not answer, the close leaves that save out
and ends within `OpenTimeout` and twice `PersistenceAttemptTimeout` together, 40 seconds by default. That
time counts from your call, or from the moment PostgreSQL stopped answering if that was later.

A `Ready` master with children can take longer, up to 70 seconds by default when PostgreSQL does not
answer either. It tells its children first and waits for those that do not answer, for all of them
together at most one `SlowPeerTimeout`, 30 seconds by default. A `Faulted` one stays within the 40.

No confirmed write is lost either way, also when a supervisor kills the process before the close has
ended. The next open then takes longer, because it has to replay the journal.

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
take longer, for example after a bulk import, or when PostgreSQL or a child does not answer.
Past the timeout the host reports the stop as failed and `app.Run()` throws, but the
container's disposal of the database still waits for the whole close, so the process does
not end before it. It ends sooner only if a supervisor kills it, and by default `docker stop`
and Kubernetes (`terminationGracePeriodSeconds`) wait for less than a close can take.
[Closing](#closing) says how long that is and what an early end costs. To let the
close finish, raise the timeout, and the supervisor's grace period with it:

```csharp
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromMinutes(2));
```

A close that throws ([Closing](#closing)) comes out of `app.Run()` too. Catch and log it there if the exit
code of the process matters.

Without a container, or to choose the moment yourself, create the database first and open it
later: `LatticeDatabase.Create(options)`, then `await database.OpenAsync()`.

## ASP.NET Core Identity

The users and roles of an ASP.NET Core Identity application can live in a Lattice database:
`Moltaro.Lattice.AspNet.Identity` registers its stores with `AddLatticeStores()`. The
[Identity guide](identity.md) goes from an empty project to a signed-in user and says what to know
before real users depend on it.
