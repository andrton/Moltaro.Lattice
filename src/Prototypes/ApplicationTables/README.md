# Application tables probe

An application keeps its stock in its own PostgreSQL tables. Every node reads the balances from
its memory and writes them with the application's own SQL. Can two nodes that calculate at the same
time ever save a wrong balance? This probe tries to make them. The design it checks is in
[the application's tables as the source](../../../docs/design/questions/application-tables.md).

It opens a `MemoryOnly` master and two children in one process, over real connections, and uses the
public API only. What the engine lacks is written here by hand: the master loads the tables, follows
the marks and tells a node at which position a mark was published. In one process that last part is
a dictionary.

Use a disposable local PostgreSQL 18 database: the probe drops and creates the schema `stock`. Set
`LATTICE_TEST_POSTGRES` in the environment to its connection string. From `src`:

```powershell
dotnet build Prototypes/ApplicationTables -c Release
$probe = 'Prototypes/ApplicationTables/bin/Release/net10.0/ApplicationTables.dll'
dotnet $probe check 20
dotnet $probe check 60 faults
dotnet $probe check 30 faults no-version
dotnet $probe measure 10
```

The second argument is a time in seconds. `callers=2` makes a check small.

- `check` lets 15 callers on two nodes move eight products between two places. Without `faults` it compares the
  memory of the node with the table after every grant of a lock.
- `faults` adds failures: every tenth operation loses its lock or stops before or after the commit,
  a connection to PostgreSQL is ended every 300 ms, and the master is replaced every 2.4 seconds.
- `no-version` leaves out the version check of the update. This run is expected to end `WRONG`: it
  shows that the probe finds a wrong balance when there is one.
- `measure` has 50,000 products in two places and no faults. Every caller starts its next operation
  as soon as the last one is done, which no person does.

At the end every balance must equal the sum of its ledger entries, none may be negative, no mark may
be left, and the memory of every node must equal the table. A run that saved nothing fails.

It is not the engine's implementation. Two masters on the same tables, rows that do not fit the schema,
deleted rows, rows that are read and not changed, changes without a mark and nodes in separate processes are not covered.

## Results of 1 January 2027

A rented ARM64 machine with 16 cores and PostgreSQL 18 in a container on the same machine, which also did other work (load average
3 to 5). One run each, two for two cores.

| Check | Movements saved | What happened |
| --- | --- | --- |
| 20 s without faults | 12,270 | At every commit the other node was behind. After a lock was granted the memory was behind in none of 13,398 cases. All balances right |
| 60 s with faults | 35,460 | 198 connections ended, 24 masters replaced. The version stopped 2,875 writes, and 36 wrong refusals were prevented. All balances right |
| 30 s with faults, without the version check | 17,604 | 15 of 16 balances wrong, as expected |

The measurement with 50,000 products in two places. On two cores PostgreSQL, the master and both nodes share them. Every caller starts
again at once, so these are limits and not the load of 15 people. Times are the median and then the p99 of a whole movement, from
asking for the lock until the saving node shows it. With two runs, the first pair belongs to the first run.

| | 16 cores | 2 cores, two runs |
| --- | --- | --- |
| The master loads 100,000 rows | 2.5 s | 2.8 s, 2.7 s |
| One caller | 264 a second; 3.6 ms, 4.4 ms | 263 and 240 a second; 3.5 and 4.9 ms, 3.7 and 7.3 ms |
| 15 callers, any product | 632 a second; 23 ms, 28 ms | 677 and 638 a second; 22 and 30 ms, 23 and 31 ms |
| 15 callers, one and the same product | 268 a second; 56 ms, 61 ms | 273 and 260 a second; 54 and 66 ms, 56 and 69 ms |
| 15 callers while two threads read memory without a pause | 654 a second; 2.0 million reads a second | 484 and 488 a second; 1.0 million reads a second |

Two nodes that loaded one after the other took 1.7 s together, about 0.9 s each. A movement is two rows of a ledger, two
balances and a mark. Fifteen callers save only 2.4 to 2.7 times as much as one. PostgreSQL may serialize the commits of transactions that
send `NOTIFY`; that was not checked here.
