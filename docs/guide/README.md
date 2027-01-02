# User guide

For a developer building an application on Lattice. Start with the
[README](../../README.md): what Lattice is, what works today and a first program. These
pages add what you need once the first program runs.

| Page | Read it when |
| --- | --- |
| [Schema](schema.md) | You declare entity types: binding a class, text settings, nested values, keys with several fields, versions, open enums, indexes over the members of a collection, unique indexes, the compiled form |
| [Reading](reading.md) | You read data: owned copies, reading in place, searching an index, waiting for the position of a write before you read |
| [Writes and their outcomes](writes-and-outcomes.md) | You write data: batches, partial updates, versions, and what to do when a write fails or its reply is lost |
| [Named advisory locks](advisory-locks.md) | Callers on different nodes need to coordinate an edit across reads and writes |
| [Master and children](replication.md) | You run read replicas: naming the database, securing the port, a child that falls behind or disconnects, local status |
| [Hosting a database](hosting.md) | You keep data in PostgreSQL, choose where a master listens for its children, size the memory budget, close a database, register it with dependency injection |
| [Your own tables in memory](application-tables.md) — **planned, not built yet** | Your data is in PostgreSQL tables of your own and you want to read it from memory on every node: how it will work, why the result is right, when to use it and when not |
| [ASP.NET Core Identity](identity.md) | You keep the users and roles of an ASP.NET Core application in Lattice: from an empty project to a signed-in user, durable users, several servers |

The [samples](../../src/Moltaro.Lattice.Samples/README.md) run every feature in order, from
simple to complex. The XML documentation of each public member states its exact behavior and
errors.
