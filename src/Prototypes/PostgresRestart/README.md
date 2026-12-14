# Save, stop and reopen a PostgreSQL master and two children

Use this scenario to check that data survives complete process replacement.
It exercises the public Lattice API. The children connect only to the master.
Run on a Linux host with .NET 10, Bash, GNU timeout, Python 3 and Docker.
The script starts its own disposable PostgreSQL 18 instance on loopback.
It does not need an existing database or connection string.

From `src`:

```bash
dotnet build Prototypes/PostgresRestart -c Release
bash Prototypes/PostgresRestart/run.sh 100000 500
bash Prototypes/PostgresRestart/run.sh 12000 1 32
```

The first number is the product count. The second is the size of each
explicit atomic batch. Set it to one for individual inserts. For those
inserts the optional last number selects concurrent callers. Each waits
for its previous write before issuing another. Report separate rates for
these cases since a batch shares one outcome across its members.

1. Create a fresh store, insert products, change the first product and
   delete the last. Save the confirmed position and exit.
2. Restart PostgreSQL. Open a new master without supplying a schema.
   Wait for Ready at the recorded position.
3. Start two child processes concurrently. Each node checks all values,
   the deletion and the unique SKU index before signaling success.
4. Change a second product. Both children wait for the confirmed
   position and verify the resulting data. All three processes exit.
5. Reopen the store again and verify the final position, values and index.

A mismatch or failed process fails the scenario. Marker files coordinate
the checks and carry expected positions. Lattice recovers the data from
PostgreSQL. There is no shared application heap.

`ready_ms` measures OpenAsync through Ready separately for each node,
excluding process creation, PostgreSQL restart and subsequent exhaustive
checks. Child times overlap. `ready_allocated_bytes` includes managed
allocations across the process during open. Child wait times after
notification cannot measure end-to-end replication latency.
This is an orderly stop and restart. It does not simulate power loss
or a broken connection during commit.
