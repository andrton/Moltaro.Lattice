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
`LATTICE_TEST_POSTGRES` in the environment. From `src`:

```powershell
dotnet build Prototypes/ApplicationTables -c Release
$probe = 'Prototypes/ApplicationTables/bin/Release/net10.0/ApplicationTables.dll'
dotnet $probe check 20
dotnet $probe check 60 faults
dotnet $probe check 30 faults no-version
dotnet $probe measure 10
```

The second argument is a time in seconds. `callers=2` makes a check small.

- `check` lets 15 callers on two nodes move eight products between two places. After every grant of a
  lock it compares the memory of the node with the table.
- `faults` adds failures: every tenth operation loses its lock or stops before or after the commit,
  a connection to PostgreSQL is ended every 300 ms, and the master is replaced every 2.4 seconds.
- `no-version` leaves out the version check of the update. This run is expected to end `WRONG`: it
  shows that the probe finds a wrong balance when there is one.
- `measure` has 50,000 products in two places and no faults. Every caller starts its next operation
  as soon as the last one is done, which no person does.

At the end every balance must equal the sum of its ledger entries, none may be negative, no mark may
be left, and the memory of every node must equal the table. A run that saved nothing fails.

It is not the engine's implementation. Two masters on the same tables, rows that do not fit the schema,
deleted rows and nodes in separate processes are not covered.
