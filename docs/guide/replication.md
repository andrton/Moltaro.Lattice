# Master and children

A child is a read replica: a full copy of the database in its own memory, in the same
process as its master or in another. It loads the whole database from the master, builds its
own indexes, applies each change at its committed position and answers reads locally. A write
through a child is sent to the master. Application code uses both through the same interface.

## Security of the replication port

**The replication port must be reachable only from the nodes of the database.** The engine
authenticates nobody there: the handshake checks that a peer is compatible (the same
database name, database identity, history, schema and format), not who it is, and there is
no shared secret and no TLS. The database name is not a secret either: it keeps a child from
loading another database through a wrong address, not from a peer that gives a false name.
Whoever reaches the port can load the whole database and write to it as a child does.
A host name in `ListenUri`, `0.0.0.0` or `[::]` can open the port at several addresses of the
master's machine, a public one included. To open it at one address alone, give that IP address
([where a master listens](hosting.md#where-a-master-listens)).
A child also trusts the endpoint at `MasterUri`: control who can change that address and its
name resolution. Use a trusted network, or provide authenticated encryption at the deployment
boundary. The reasons are in
[Q15](../decisions/replication-and-hosting.md#q15-configured-master-and-child-connection).

## Naming the database

Suppose two databases run side by side, `orders` and `billing`, each with its own master. A
child of `orders` is started with the address of the `billing` master: a configuration was
copied, or a port was reused after a restart. Without a check it would load the `billing`
data and serve it as orders.

So every master and every child names its database in `DatabaseName`, and a master and all of
its children use the same name. A name has one to 63 characters, each a lowercase ASCII
letter, a digit, `-` or `_`, and starts with a letter, such as `orders` or `billing_eu-2`.
There is no default: options without a name, or with one that breaks this rule, are refused
with `InvalidConfiguration` before anything connects. Nothing is trimmed or lowercased for
you: `Orders`, and `orders` with a trailing space, are refused, not corrected.

```csharp
var childOptions = new LatticeDatabaseOptions
{
    DatabaseName = "orders",
    Role = LatticeRoleEnum.Child,
    PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
    MasterUri = new Uri("lattice://orders-master:7400"),
};
```

The master and the child send their names when they connect. When the names differ, the
child's open fails at once with `InvalidConfiguration`. The message names the master's
address, the name the master serves and the name the child was given. Nothing is loaded and
the child is closed; the master and its other children are not affected. The child does not
try again, because the master at that address would answer the same; a longer `OpenTimeout`
does not help.

If this happens, read the two names in the message. If the address is wrong, correct the
child's `MasterUri`. If the child's name is wrong, correct its `DatabaseName`. Then open a
new child. If the master's name is the wrong one, give the master the right name as the
next paragraph describes; a durable master keeps its name, so give the child that name
instead.

To rename a `MemoryOnly` database, close its children and its master, set the new
`DatabaseName` in all their options, and open them again. That costs what a restart costs:
the master opens empty, since closing a `MemoryOnly` master loses its data, and every child
loads again. A durable database cannot be renamed yet: its store keeps the name it was
created with, so give its children that name; see
[hosting a database](hosting.md#keeping-data-in-postgresql).

## Starting a child

An address is `lattice://host:port`. Give the children the address that the open master reports in
its `ListenUri`. If the master listens at `0.0.0.0` or `[::]`, give them the name or an address of
its machine instead, with the same port
([where a master listens](hosting.md#where-a-master-listens)). Use matching builds on both ends.

A child keeps trying to reach its master for `OpenTimeout`, 30 seconds by default, so it may
be started first. If it reaches nothing or receives nothing in that time, opening fails with
`Unavailable`, and
[the exception says why it did not reach the master](hosting.md#when-a-child-cannot-reach-its-master).
A load that keeps arriving is not ended by the timeout, however slowly it arrives: the timeout
counts only while the child waits for the next byte, and every byte starts it again. Your
application can go on writing all the while, however long the load takes.

If the child cannot hold the initial state, or your application writes more during the load than
the master keeps for the child, opening fails with `Unavailable`; try again after the
burst of writes. If it fails again and again,
[give the load more room](#when-a-load-cannot-keep-up-with-your-writes).

A child requires `MemoryOnly`. When an open child is short of memory or root slots, it pauses
at the next change, serves local reads at the position it has applied, and resumes in order
when capacity returns. A child that has to load the whole database again
[needs the memory for it](#a-child-with-too-little-memory).

## When the other end goes quiet

Suppose a machine loses power, or a network cable is pulled. Nothing tells the other end that
the connection is gone. So each end listens for the other: a node with nothing to send still
sends a small heartbeat every few seconds, and a node that receives nothing for a while
treats the other as lost. That time is `PeerSilenceTimeout`: 30 seconds on a master and 20 on a
child, unless you set it. Every byte that arrives starts it
again, and a byte has arrived once it reaches the machine, even when the instance there is too
busy to read it.

**A child that hears nothing from its master** stays `Ready` and reports `Disconnected` with
the reason `MasterTimeout`. It still answers local reads, which may be stale.

**A master that hears nothing from a child** ends the connection of that child and goes on
without it.

Either way the child has lost its [locks](advisory-locks.md#when-the-child-that-holds-a-lock-goes-silent)
and [connects again by itself](#when-a-child-falls-behind-or-disconnects).

| What happened to the child | What follows |
| --- | --- |
| Its process ended, and its machine runs | The system closes the connection, so the master usually notices at once. |
| Its machine died | The master notices after its `PeerSilenceTimeout`. |
| It is cut off from the network, but still runs | Each end notices by itself, after its own `PeerSilenceTimeout`. Until then the child believes that it is connected. |
| Its process was frozen, in a debugger or a suspended virtual machine | A pause of less than two thirds of the master's timeout, 20 seconds by default, usually changes nothing. After a longer one the child can find itself disconnected. |
| It runs, but blocking calls, such as `Task.Wait`, hold every thread of its thread pool | It sends no heartbeats until a thread is free, so the same holds as for a frozen process. |
| It loads the database, or builds its indexes at the end of the load | It is not taken for lost: the master sees that it takes the data, and after that it sends heartbeats. The load may take as long as it needs, if [what you write meanwhile](#when-a-load-cannot-keep-up-with-your-writes) is not too much. |
| It is busy with a large change, or waits for memory | It still sends heartbeats, so it is not silent. But the master disconnects it if it has not applied a change within the master's `SlowPeerTimeout`. |

The default suits most applications. If you change it, change it on the node that waits:

- **Shorten it** when callers wait for locks that a dead child may hold. Do so on the master and
  on its children alike, since a child that is cut off goes on working
  [under a lock it has lost](advisory-locks.md#when-the-child-that-holds-a-lock-goes-silent)
  until it notices by itself. Keep the value of a child at two thirds of the master's, or below,
  as the defaults do: the child then usually notices before its locks go on. The price is that a
  healthy node that pauses can be disconnected too. Its child connects again, but its locks are
  gone and its writes in flight can have an unknown outcome.
- **Lengthen it** when your machines or your network pause for longer and recover, as a virtual
  machine can while it is moved: on the master for children that pause, on the children for a
  master that pauses, on all of them for the network. Raise `SlowPeerTimeout` on the same nodes.
  It is 30 seconds too, and while writes go on it ends the connection just the same: on the
  master when a child has not confirmed a change, on a child when a write through it has no
  answer. [Delivery settings](#delivery-settings-on-the-master) says what else it changes. The
  locks of a child that really died are then held for longer.

  Lengthen it on the master too if children load over a very slow path, below about 1 Mbit/s. When the
  master has sent the last of the data, up to several MB can still be on their way. They have to reach
  the child within this time, since it sends its first heartbeat after them. Otherwise the master takes
  the child for lost near the end of the load, and the load begins again or the open fails. At 0.5
  Mbit/s, 4 MB take about 64 seconds: set two minutes.

The values need not be equal. Each node tells the other how often it wants a heartbeat, a third
of its own timeout. Values from three milliseconds to one day are accepted; others give
`InvalidConfiguration`.

## When a child falls behind or disconnects

Suppose the network between the nodes fails for a few seconds. The child connects again by itself
and goes on from the last change it has applied. It loads nothing, and you do nothing. It tries at
once, then after pauses that grow from 100 milliseconds to 5 seconds, for as long as it is open.
After a longer outage or a restart of the master it may have to
[load the whole database again](#when-a-child-loads-again), by itself too. Only the last five
rows need you:

| What happened | What the child does |
| --- | --- |
| The network was gone for less than about 30 seconds | It goes on, unless more was written than `PendingDeliveryByteLimit` allows. |
| The network was gone for a minute, or an hour | It goes on if nothing was written meanwhile. Otherwise it loads again. |
| A durable master was restarted | It goes on if it has every change and nobody writes before it is back. Otherwise it loads again. [On a busy database, expect that](#when-a-child-loads-again) of all children at once. |
| A `MemoryOnly` master was restarted | It loads the new database, which is empty at first: the restart lost the old data. |
| PostgreSQL failed over and lost writes the child holds | It loads again. |
| A proxy between the nodes closed the connection normally | It loads again if anything was written meanwhile: the master takes the child for closed and keeps nothing for it. |
| It has to load again, and more is written during a load than the master keeps for it | It begins the load again and again. Its status goes round `Loading`, `CatchingUp`, `Connecting` with `ConnectionLost`. [Give it more room](#when-a-load-cannot-keep-up-with-your-writes). |
| Its loads fail one after the other, though the master answers | It reports `ReloadFailed` and goes on trying. [Find the cause](#when-the-reason-is-reloadfailed). |
| The master was opened with a new schema | It reports `SchemaChanged`. [Open a new child](#when-the-master-has-another-schema). |
| The master moved to another address | It keeps trying the old one. Open a new child with the new `MasterUri`. |
| Its address now leads to a database of another name | It reports `MasterRefused`. [Correct it](#when-the-master-refuses-the-child). |

A master that becomes `Faulted` disconnects its children too. Close it at once, and read
[what to do first](hosting.md#when-postgresql-cannot-be-reached) before you open it again: another
master may have taken its place. Once a master is open at the same address, the children come back as
after a restart.

Until the child is back, or begins to load, it is `Ready` and `Disconnected`:

| What you call on a disconnected child | What happens |
| --- | --- |
| A read | It answers from what the child has, which may be stale. |
| `WaitForPositionAsync` | It keeps waiting. It succeeds if the child is back in time, and otherwise fails with `SynchronizationTimeout` instead of letting you read older data as current. A position from a database the child has not loaded yet fails at once with `HistoryMismatch`: wait again once the child is `Ready` and `Connected`, or on another node. |
| A write, or a lock | It fails with `Unavailable`. Nothing was executed. Try again when the child is connected. |
| `GetOperationStatusAsync` | It answers `Unknown`. Ask again when the child is connected. |

A new connection does not carry on what was under way when the old one ended:

- **A write.** The database never sends it a second time. `Unavailable` says that it did not run.
  `IndeterminateOutcome` says that it may have run: once the child is connected, look it up by its
  operation ID ([writes and outcomes](writes-and-outcomes.md#when-the-reply-is-lost)). A write the
  master had already confirmed only waits until the child has applied it, and succeeds if the child
  is back in time. If it is not back in time, the write ends in `SynchronizationTimeout` with a
  `CommittedPosition`: it is saved, so do not repeat it.
- **A lock.** It is lost, and connecting again does not bring it back.
  [Take it again](advisory-locks.md#after-the-loss-of-a-lock) before you go on.

### When a child loads again

While a child is away, the master keeps the changes it misses: for 30 seconds (`SlowPeerTimeout`),
and up to `PendingDeliveryByteLimit`. The same limits hold for a connected child that is slow. Past
them the master disconnects it. The other children go on.

When the master no longer has what the child lacks, the child loads the whole database again. You
do nothing, and the objects your application holds, such as sets, indexes and batches, stay usable.
But for the time of the load this node cannot answer, because a child never holds two copies of the
database:

| | Its old data, until the new data begins to arrive | The load |
| --- | --- | --- |
| Status | `Ready`, `Disconnected`, reason `ReloadRequired` | `Loading`, then `CatchingUp` |
| A read | It answers at once. What it returns is stale. | It waits and answers from the new data. Once the load has taken two seconds (`ReloadReadTimeout`), reads fail with `Unavailable` at once until it is over. |
| An enumeration or a search already under way | It goes on. | Its next step fails with `Unavailable`. Begin it again. |
| `WaitForPositionAsync` | It keeps waiting. A position from a database the child has not loaded yet fails at once with `HistoryMismatch`: wait again once the child is `Ready` and `Connected`, or on another node. | It keeps waiting, and succeeds once the child is `Ready` with that position. If the new data does not hold that write, it fails with `HistoryMismatch`, or after a failover possibly with `SynchronizationTimeout` ([reading your own writes](reading.md#reading-your-own-writes)). |
| A write, or a lock | It fails with `Unavailable` at once. Nothing was executed. | The same. |

After the load a child can hold less than before: a new database when a `MemoryOnly` master was
opened again, or a store that lost writes in a failover. If a write was in flight, look up its
outcome once the child is `Ready`. If the lookup fails with `HistoryMismatch`, the master started a
new database and the write is gone with the old one. Read what the database holds now and decide
whether to make it again.

[ReconnectSample.cs](../../src/Moltaro.Lattice.Samples/Replication/ReconnectSample.cs) shows a child
that loses its master and loads from the next one.

**How long your application can stand still.** A read that waits holds its thread. In a web application
each new request that reads takes another thread, until none is left for anything else. For the time of
`ReloadReadTimeout`, two seconds by default, the whole application can stand still, its health check
included. A longer value lengthens exactly that. The time is one for the whole load, and not for each
read, so when it is up, the application answers again: requests that need no database as always, and
reads with an error that you can turn into "try again in a moment".

With the default, a health check that gives up after one second can miss once. Let it act only on
several misses in a row. If you cannot accept that the application stands still for so long, set a
smaller value, or zero, with which reads fail at once while the child loads.

A load that ends within that time is only a short pause for your callers. How long yours takes depends
on the size of the database and on the network between the nodes.

Measured with small entities (users, each in three indexes) on a machine with 16 cores that ran both
nodes, so without a network between them:

| Entities | Their memory in the child | It loads again: time without data | It opens in a new process |
| --- | --- | --- | --- |
| 10,000 | 3 MB | 0.03 to 0.25 seconds | 0.4 seconds |
| 121,000 | 32 MB | 0.6 seconds | 2 seconds |
| 1,000,000 | 263 MB | 5.5 seconds | 7 seconds |

A child with 4 processors took as long as one with 16, at both larger sizes. The first open of a
process takes longer because .NET still compiles and optimizes the code of the load while it runs. So
if your child opens in less than two seconds, a later load normally fits into the default.

Interpolated from this table, and not measured: with such entities a load of up to about 360,000 fits
into the default of two seconds, and one of about 180,000 into one second.

Most of the time passes after the data has arrived, while the child builds its indexes: more indexes
or a slower processor lengthen it.

Raise the value only when your database takes a little longer to load than the default, and your
callers would rather wait than get an error. Keep it well below the `PeerSilenceTimeout` and the
`SlowPeerTimeout` of the master, 30 seconds each: the load needs threads too, and a child whose reads hold
all of them for that long is taken for lost and has to load again.

Before you read in a background worker, let it wait with
`WaitForPositionAsync` for the position it needs: this holds no thread, and you can give it as long as
the load may take. A worker that depends on no write checks that `database.State` is `Ready` before it
reads.

**Behind a load balancer.** If other nodes can answer, take this one out while it loads. Let the
health check of the load balancer ask for the state:

```csharp
app.MapGet("/health/ready", (ILatticeDatabase database) =>
    database.State == LatticeDatabaseStateEnum.Ready
        ? Results.Ok()
        : Results.StatusCode(StatusCodes.Status503ServiceUnavailable));
```

and set `ReloadReadTimeout` to `TimeSpan.Zero`, so that a request that still arrives fails at once
and can go to another node, and the health check always gets its answer. Use this check only to take
the node out of the load balancer. A check that restarts the process would end the load, and it would
begin again from the start.

**When you restart the master of a busy database,** expect all its children to load at the same time.
Each finds the master at most 5 seconds after it is open. Until then it answers reads from its old
data, and during its load it cannot answer. The master answers as soon as it is open. In the
measurement above, ten children that loaded at once were all back after 0.8 seconds with 121,000
entities, and after 7.4 seconds with 1,000,000. Between machines, add the time to send the whole
database once to each child. So restart the master when few requests come, or let your load balancer
send them to the master meanwhile.

**Do not call the database in a view callback.** The load waits until every `TryView` callback on
the child has returned, because the callback reads the old data. The status then says `ViewCallback`,
and there is no time limit. The time of `ReloadReadTimeout` runs meanwhile, so a callback that takes
long makes other reads fail. A callback that reads the same database waits for the load, which waits
for the callback, until that time is up and ends the read.

### When a load cannot keep up with your writes

Your application goes on writing while a child loads, and the master keeps each change for the child
until the load is over. The load may take as long as it needs. But when the changes are more than
`PendingDeliveryByteLimit`, at most 32 MiB by default, the master gives the child up, and the load begins from
the start. If your application writes as much as before, the next load ends in the same way. Such a
child does not catch up. It falls further and further behind its master.

You see it in the status of the child, which goes round in a circle: `Loading`, `CatchingUp`, then
`Connecting` with the reason `ConnectionLost`, although the network is fine. In between it can be
`Ready` for a moment, with data that is already some seconds old. A child that opens for the first
time meets the same limit, and its load takes longer in a new process: its open fails with
`Unavailable`, or it succeeds and the child then goes round in the same way. The status of the master
shows it too: `PendingDeliveryBytes` climbs to `PendingDeliveryByteLimit`, falls to nearly zero and
climbs again. How fast it climbs during a load is how much your application writes.

Raise `PendingDeliveryByteLimit` on the master. Take twice what your application writes in the time of
a load: at 10 MB a second and a load of 5 seconds, 100 MB. The master needs that memory beside its
`MemoryLimit`, and only while a child is behind.

Check your network too. It has to carry two things:

- What your application writes all the time. 10 MB a second need more than 80 Mbit/s, and no setting
  helps a child whose network carries less.
- What the master kept during the load. Once the child is `Ready`, it has the `SlowPeerTimeout` of the
  master, 30 seconds, to receive and apply it: 32 MiB need about 9 Mbit/s, 100 MB about 30, 1 GB about
  300. A child that does not manage that is disconnected although `PendingDeliveryBytes` stayed below
  the limit, and may have to load again. If only this is too much for your network, raise
  [`SlowPeerTimeout`](#delivery-settings-on-the-master) on the master.

With a `PendingDeliveryByteLimit` of 32 MiB, which is the default from a `MemoryLimit` of 160 MiB on,
and the users of the [table above](#when-a-child-loads-again), whose changes take about 180 bytes each:

| Entities | Measured: the child is back after one load at | Measured: it does not come back at | Computed, not measured: a load just fits at |
| --- | --- | --- | --- |
| 121,000 | 100,000 changes a second, the most that was tried | not reached | about 330,000 changes a second |
| 1,000,000 | 10,000 changes a second | 50,000 changes a second | about 34,000 changes a second |

The computed numbers are an upper bound, because writes make a load slower. Plan for half of them at
most. Larger changes, a slower processor and the network between your nodes lower all of them. With the
limit raised to 185 MiB, twice what was written during a load, the child with 1,000,000 users was back
after one load at 100,000 changes a second too.

A master takes new options only when you open it again. A durable master keeps its data over that, but
on a busy database all its children then load again. A `MemoryOnly` master loses all of its data, so do
not open it again for this alone: set the larger limit for its next start. Until then, let the child
load while your application writes less, for example after a nightly import instead of during it.

A child that has been open tries again by itself, at most 5 seconds after each load that ended, and is
back with the first one that fits. A child whose first open failed does not try again: open a
new one when fewer writes come.

### A child with too little memory

A load needs as much memory as the open of a child. If the database has grown since, it may no
longer fit. The child then frees everything and tries once more. When that fails too, it stops: it is
`Faulted` with the reason `Memory`, every call fails at once with `Unavailable`, and it tries nothing
again, because the next load would fail in the same way. Raise `MemoryLimit`, or give the process
more memory. Then close the child and open a new one; if the database comes from dependency
injection, restart the process.

### When the master refuses the child

`MasterRefused` says that the child reached something that will not serve it: a master of another
`DatabaseName`, an instance that is not a master, or another version of Lattice. Correct the
address, the name or the version. The child asks again every 5 seconds, so it comes back by itself
once the master accepts it. If the mistake is in the options of the child, close it and
open a new one with the right ones.

### When the master has another schema

Suppose you deploy a new version of your application, and it opens a `MemoryOnly` master with a changed
schema. (A durable master refuses a changed schema when it opens, so there you meet this only after a
move to a new store.) A child keeps the schema it was opened with, so it cannot load the new database.
It reports `SchemaChanged` and serves its old data, which is stale. Close it and open a new one: it
takes the schema of the master. If your application uses entity classes, the process of the child needs
the new version of them too, so deploy the new version there as well.

If you roll the master back instead, you do nothing. The child asks again every 5 seconds and, once the
old schema is back, loads the database of that master by itself.

### When the reason is `ReloadFailed`

`ReloadFailed` says that a child had to load again, reached its master and began, and that something
went wrong which is neither the network nor the memory. Such a child has nothing to serve: its reads
wait and then fail as during a load. It tries again by itself, at most 5 seconds after each failure,
and once a load succeeds, everything is as before.

If the reason stays, find the cause. The error of a read has it as its `InnerException`: what ended
the last load that failed in this way. A later load that was only lost with its connection does not
replace it.

```csharp
try
{
    users.Get(1L);
}
catch (LatticeException error) when (error.Error == LatticeErrorEnum.Unavailable)
{
    logger.LogError(error.InnerException, "The child cannot load the database");
}
```

Compare the versions of Lattice on the two nodes, which should be the same. If they are, report the
problem to the project, with that exception.

### When a child does not come back

With `MasterRefused` or `SchemaChanged` a child normally keeps serving what it has. Only a child that
was already loading when it met such a master has nothing left: it is `Connecting` with that reason,
and its reads wait and then fail as during a load. A child with `ReloadFailed` has nothing left either.

If a child stays `Ready` and `Disconnected` with `MasterClosed`, `ConnectionLost`, `MasterTimeout`,
`WriteTimeout` or `Unknown`, it has not got a usable answer from a master since. The reason says how
the connection ended, not why the child is not back. The error of a write or a lock request that failed
on the child tells you that: the `InnerException` of the `Unavailable` is the failure of the last
attempt to reach the master. [This table](hosting.md#when-a-child-cannot-reach-its-master) says what to
do about it; an `OperationCanceledException` means the same as `TimedOut` there. Without an
`InnerException` no attempt had failed by then. One can take up to the child's `OpenTimeout`, 30 seconds
by default, so look at the error of a later call. Check also that the master is `Ready`. If it is,
compare the versions of Lattice on both nodes: a master of a very different version cannot read what the
child asks, and hangs up without an answer.

### How often a child tries

Keep the defaults unless you have many children or need them back sooner. A child that loses its
master tries at once. `ShortestReconnectPause`, 100 milliseconds, is the pause after the first failed
attempt. Each further pause is twice as long, up to `LongestReconnectPause`, 5 seconds. A connection
that is lost again within `LongestReconnectPause` counts as a failed attempt, and so does a load that
does not reach its end. So on a network that fails again and again the pauses grow too, up to
`LongestReconnectPause`. After `MasterRefused` or `SchemaChanged` every pause is
`LongestReconnectPause`. A child that opens pauses in the same way until its `OpenTimeout` has passed.
Shorter pauses find the master sooner and cost it more attempts from every child while it starts.
Lengthen them if many children together burden a master that is starting.
Keep `LongestReconnectPause` well below the master's `SlowPeerTimeout`: a child that comes back
later than that needs a new load if anything was written. Values from one millisecond to one day are
accepted, the shortest not above the longest; others give `InvalidConfiguration`.

### Delivery settings on the master

Start with the defaults. Change them only when a normal burst of writes, or what your application
writes during a load, disconnects a child you want to keep, when your network fails for longer than
30 seconds, or when children that start together fail to open.

- `PendingDeliveryByteLimit` is how much change history each child may have outstanding,
  plus its single largest change. It defaults to the smaller of 32 MiB and one fifth of the
  memory budget. A larger value gives children more room during bursts and
  [during a load](#when-a-load-cannot-keep-up-with-your-writes), and lets the master hold more
  memory outside `MemoryLimit`; the history is shared by all children.
- `SlowPeerTimeout`, 30 seconds by default, is how long a child has to confirm each change
  from its publication, even while disconnected. For a child that loads the time begins once it is
  `Ready`. It also limits a stalled send, and gives all
  connections together that long to finish when the master closes or becomes `Faulted`. A new
  connection has a third of it to introduce itself.

  Raise it when your network fails for longer than 30 seconds and the children should go on without a
  new load; raise `PendingDeliveryByteLimit` with it then. Raise it also when a child needs longer than
  this to apply a large change, or to receive and apply
  [what was kept during its load](#when-a-load-cannot-keep-up-with-your-writes).

  A higher value has its price. The master holds more memory for a child that is behind or away, and
  closing the master can take longer. `OperationRetention`, 15 minutes by default, has to cover this
  time, the `SlowPeerTimeout` of the child and two minutes more. Raise it when the two timeouts together
  are longer than 13 minutes; otherwise a write through a child can be refused with `OperationExpired`
  ([writes through a child](writes-and-outcomes.md#writes-through-a-child)).
- `ConcurrentChildLoadLimit`, 10 by default, is how many children the master loads at once.
  A child beyond the limit waits for a turn; if no turn frees within its own `OpenTimeout` or
  the master's, its open fails with `Unavailable`. A child that loads again does not fail then: it
  tries again after a pause. Raise `OpenTimeout` on the master and the child, or the limit at the
  cost of memory and read latency on the master while the children load.

```csharp
var masterOptions = new LatticeDatabaseOptions
{
    DatabaseName = "orders",
    PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
    Schema = schema,
    ListenUri = new Uri("lattice://localhost:7400"),
    PendingDeliveryByteLimit = 48L * 1024 * 1024,
    SlowPeerTimeout = TimeSpan.FromMinutes(1),
};
```

Use a positive byte count, a positive limit and a timeout above zero and at most one day;
other values give `InvalidConfiguration`.

## Checking local status

`GetLocalStatus()` works on either role, even while opening or closing. It reads local memory
and sends no request. For example, to find out why a child stopped advancing:

```csharp
var status = child.GetLocalStatus();
Console.WriteLine($"{status.ObservedAtUtc:u} {status.State} {status.Connection} {status.Reason}");
if (status.Position is { } applied)
{
    Console.WriteLine($"Last applied position {applied}");
}
```

A missing number or position means it was unavailable; zero is a measurement. Counters are
sampled independently, and `ObservedAtUtc` says when sampling ended. A connected child can
still lag, and a quiet connection says nothing about the master's health. Each call creates a
new object: check on demand or on a timer, not in a busy loop.

| Observation | What to check |
| --- | --- |
| `Connected` with `Memory` or `RootSlots` | The child waits for space to receive or apply a change. Check its budget and let long reads finish; it resumes when space returns. |
| `Ready` and `Disconnected` | The child [connects again by itself](#when-a-child-falls-behind-or-disconnects). `MasterClosed`: the master was closed or became `Faulted`. `ConnectionLost`: the connection broke. `Unknown`: the cause is not known. If it lasts, [find out why](#when-a-child-does-not-come-back). |
| `MasterTimeout` | The child read no byte from its master in time. Check the connection and the load on both nodes. |
| `WriteTimeout` | A forwarded write or lookup timed out after the sender took it, and the child disconnected. Look up the write once it is connected again. |
| `MasterRefused` | The master is another database, not a master, or another version. [Correct it](#when-the-master-refuses-the-child); the child then comes back by itself. |
| `SchemaChanged` | The master has another schema. [Open a new child](#when-the-master-has-another-schema). |
| `ReloadFailed` | The child has to load again, and each load fails after it has begun. It has nothing to serve and goes on trying. [Find the cause](#when-the-reason-is-reloadfailed). |
| `ReloadRequired` | The child cannot go on from where it was, and its reads are stale. It [loads again by itself](#when-a-child-loads-again). If this lasts, other children load before it (`ConcurrentChildLoadLimit` in the [delivery settings](#delivery-settings-on-the-master)), the master has no memory free for the load, or the master is gone again. |
| `Loading` or `CatchingUp` on a child that was `Ready` | It [loads again](#when-a-child-loads-again). Reads wait during the first two seconds of the load, by default, and then fail until it is `Ready`. |
| `Loading` with `ViewCallback` | The load waits for a `TryView` callback of your application. If this stays, look for a callback that waits, does I/O or calls the database. |
| `Connecting` on a child that was `Ready` | Its load ended before it was complete, and it tries again. The reason says why. It has nothing to serve until then, so reads wait or fail as during the load. If it comes to `Loading` and falls back again and again with `ConnectionLost`, [the load needs more room](#when-a-load-cannot-keep-up-with-your-writes). |
| `Ready` with `StoreNotConfirming` on a master | PostgreSQL answers and does not confirm, mostly because a synchronous standby is away. Reads go on, and no write succeeds until it confirms again. [What to do](hosting.md#when-the-standby-is-away). |
| `Faulted` with `Memory` | The child has [too little memory](#a-child-with-too-little-memory) for the database. |
| `Faulted` | The instance has stopped. Close it and open a new one, or only close it if [another master has replaced it](hosting.md#when-postgresql-cannot-be-reached). Then [resolve the outcomes](writes-and-outcomes.md#when-the-reply-is-lost) of its writes. |

- `MemoryUsedBytes` against `MemoryLimitBytes` shows the budget; the charge can exceed the
  limit while a delete uses its reserve.
- On a master, `PendingDeliveryBytes` counts retained history once across children. It does
  not tell how far one child lags.
- `QueuedWrites` counts admitted, unfinished writes on a master, and on a child only writes
  still waiting for the sender. A batch counts once.
- `MaintenanceFailure`: with `StoppedBeforeMutation` service continues but space may run
  short; with `IntegrityUncertain` the instance faults.
- On a Ready durable master, `CheckpointFailures` counts the background checkpoints that
  failed in a row; it returns to zero when one succeeds. Writes go on meanwhile, but a reopen
  replays more journal. A count that keeps growing points to a problem with PostgreSQL or the
  network, or to saves that are [stuck after a network fault](hosting.md#keeping-data-in-postgresql).

A child cannot request the master's live status yet. See the
[master and child sample](../../src/Moltaro.Lattice.Samples/Replication/MasterAndChildSample.cs).
