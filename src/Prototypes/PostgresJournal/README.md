# PostgreSQL journal probe

How many small commits can this server confirm? How fast can a fresh
reader scan the result? Run this synthetic experiment before measuring
engine integration. It uses Npgsql directly, without Lattice.

Use a disposable local PostgreSQL 18 database with permission to create
schemas. Set `LATTICE_TEST_POSTGRES` in the environment. The probe
checks loopback, fsync, full_page_writes and synchronous_commit.
The write and read comparisons create and drop their own random
schema. An interruption can leave it in the disposable database.

From `src`, build once and run individual cases.

```powershell
dotnet build Prototypes/PostgresJournal -c Release
$probe = 'Prototypes/PostgresJournal/bin/Release/net10.0/PostgresJournal.dll'
dotnet $probe plain 1 137 5
dotnet $probe prepared 1 137 5
dotnet $probe call 1 137 5
dotnet $probe prepared 32 137 5
dotnet $probe read 1 137 500000
```

## Write cases

Arguments are method, connections, payload bytes and timed seconds.
Each connection waits for acknowledgment of its previous insert.
There is no application queue, batch or delay to form a group. A row
has an identity primary key and one binary payload of at least eight
bytes. The first eight bytes identify the writer and its operation.
The remaining bytes come from a fixed pseudo-random template.

- `plain` executes an unprepared INSERT returning its position.
- `prepared` prepares that statement once on each connection.
- `call` prepares a CALL to a PL/pgSQL procedure doing the same insert
  with the assigned position as an output parameter.

Connection setup, preparation and one second of warm-up precede the
common start. Throughput includes the last completion. Percentiles
cover individual database calls. The client keeps acknowledged positions
and timings for verification, so use bounded runs. After writers stop,
each read method verifies all positions and bytes, including warm-up.
Use the separate read mode to compare scan rates.

Identity allocation can precede commit. Concurrent transactions can
commit in a different order or leave holes on rollback. The parallel
test measures independent appends. It cannot certify an ordered
recovery boundary, a crash-safe retry protocol or engine throughput.

## Read case

Use one connection. The last argument is a row count. The probe seeds
the table by binary COPY, warms each method once and rotates the order
over four rounds. All four scan in position order and verify every
byte, including length and correspondence to the returned position.

| Label | Access |
| --- | --- |
| select | SELECT with a new byte array per row |
| sequential | SequentialAccess with a new byte array per row |
| copy | Binary COPY TO with a new byte array per row |
| getbytes | SequentialAccess and GetBytes into one reusable buffer |

Report the median of the four scans. MiB/s counts payload alone.
Allocated bytes cover the synchronous reading thread during each
scan. These are warm reads including validation. Cold storage access,
building indexes and loading native objects are separate measurements.

## First read in a fresh client

Use a dedicated disposable server. Seed a new schema once. It remains
there for separate client processes. Dispose of the server after the
experiment.

```powershell
$env:LATTICE_JOURNAL_SCHEMA = 'journal_' + [Guid]::NewGuid().ToString('N')
dotnet $probe seed 1 137 1000000
dotnet $probe scan 1 137 1000000
dotnet $probe scan 4 137 1000000
```

Keep the table immutable. Each reader verifies its own disjoint
position range and reuses a byte buffer. The setup timer starts in
managed code and covers the connections and initial settings check.
The scan timer includes reader startup and validation. The total
excludes process launch and PostgreSQL restart. Parallel scans do
not combine rows into a single ordered stream or share a snapshot.
The command does not reset caches. Reading the journal can warm them.
Record cache state separately when comparing cold and warm starts.
