# Samples

Runnable samples of the intended use of Moltaro.Lattice, as a learning path from simple to
complex. From `src`, `dotnet run --project Moltaro.Lattice.Samples` runs them in the order
below and prints "Sample 3 of 26: …" before each.

The default run needs no PostgreSQL server. To try sample 23, set
`LATTICE_SAMPLE_POSTGRES` to a connection string for a disposable PostgreSQL
database. Use a direct connection and an account that can create a schema.
Leave `lattice_sample` absent on the first run. The sample creates that dedicated
PostgreSQL schema and leaves it in place for later runs. If another master
holds the store, close it before running the sample again. A `lattice_sample`
schema left by an earlier build cannot be opened. Drop it before running: it
is the sample's own schema and holds only sample data. Do not drop the schema
of a store that holds your data. The sample saves user 1, reopens the
directory and checks the original result by operation ID. Each run replaces
that user's details.

A folder holds the samples of one topic and is their namespace: `Basics`, `Schema`, `Writes`,
`Limits`, `Replication`, `Indexes` and `Hosting`. The folders are topics, not steps, so the
path visits `Schema` twice: its first sample compiles the schema that the basics run on, and
the rest of it builds on the basics. `User.cs`, the class of the users of that schema, and
`Program.cs` are at the root.

A sample of a feature that is in the contract but not implemented yet is written as it will
be used. It stops where the feature is missing, the program reports where, and the path goes
on with the next sample.

`Program.cs` holds the one list of this order. It refuses to run when this table lists other
samples or another order, so a sample is added or moved in both places at once.

| # | Sample | What it teaches | Read before | Today |
| --- | --- | --- | --- | --- |
| 1 | [Schema/SchemaSample.cs](Schema/SchemaSample.cs) | Compiling the schema from its JSON descriptor, `directory.schema.json`, saving the compiled form and loading it at startup | Nothing | Runs to the end |
| 2 | [Basics/BasicCrudSample.cs](Basics/BasicCrudSample.cs) | Entities as objects of a .NET class: open a database, insert, read an owned copy with its revision, replace, update a field on that revision, upsert, enumerate, delete | Schema | Runs to the end |
| 3 | [Basics/DynamicAccessSample.cs](Basics/DynamicAccessSample.cs) | The same operations by name, as records, without a .NET class; one entity type used both ways | BasicCrud | Runs to the end |
| 4 | [Basics/ViewSample.cs](Basics/ViewSample.cs) | Reading one entity in place through a short synchronous viewer, by name, by a resolved field and through a generated view | DynamicAccess | Runs to the end |
| 5 | [Basics/KeyTypesSample.cs](Basics/KeyTypesSample.cs) | The types a primary key may have, and which key values are accepted or refused | DynamicAccess | Runs to the end |
| 6 | [Basics/CompositeKeySample.cs](Basics/CompositeKeySample.cs) | Looking up an order by warehouse and number, storing its key as a reference and reading an unnamed code of an open enum | KeyTypes | Runs to the end |
| 7 | [Basics/ClosedPropertiesSample.cs](Basics/ClosedPropertiesSample.cs) | An entity class that keeps its state behind its constructor and its methods | BasicCrud | Runs to the end |
| 8 | [Schema/SchemaDeclarationsSample.cs](Schema/SchemaDeclarationsSample.cs) | Enum types, how text is compared and stored, stable identities, and the fingerprints of a schema | Schema | Runs to the end |
| 9 | [Schema/DictionaryStringsSample.cs](Schema/DictionaryStringsSample.cs) | Text that repeats stored once for the whole database, and read back as it was written | DynamicAccess, SchemaDeclarations | Runs to the end |
| 10 | [Schema/NestedValuesSample.cs](Schema/NestedValuesSample.cs) | Owned values, Lists, Maps, Sets and references: their declarations, and the records and classes that hold them | DynamicAccess, SchemaDeclarations | Runs |
| 11 | [Writes/WriteBatchSample.cs](Writes/WriteBatchSample.cs) | Using a batch to save several entities together and release its reservation on early return | BasicCrud, DynamicAccess | Runs to the end |
| 12 | [Writes/PartialUpdateSample.cs](Writes/PartialUpdateSample.cs) | Assigning one field, changing a Set and reading per-command results from an update submitted alone or in a batch | DynamicAccess, WriteBatch | Runs to the end |
| 13 | [Writes/VersionSample.cs](Writes/VersionSample.cs) | A version on the entity type: two people save copies of one profile, the first save succeeds and writes the new version back, the second fails with a conflict and changes nothing, then succeeds from a copy read again | BasicCrud | Runs to the end |
| 14 | [Limits/MemoryLimitSample.cs](Limits/MemoryLimitSample.cs) | The memory budget of an instance, many writes at once, and a write the budget cannot hold | BasicCrud | Runs to the end: the budget holds every write it makes, so none is refused |
| 15 | [Limits/ReadLimitsSample.cs](Limits/ReadLimitsSample.cs) | Limits on the temporary memory and the time of one enumeration and of one search through an index: one that stays within them, one that a limit stops, and a page that fits where the whole search does not | BasicCrud | Runs to the end: the second enumeration and the search of a department are stopped by the small limit, and the page fits |
| 16 | [Replication/MasterAndChildSample.cs](Replication/MasterAndChildSample.cs) | Writes through a child, a wait for the position of a write, inspecting local status and reading after disconnection | BasicCrud | Runs to the end |
| 17 | [Replication/OperationRetrySample.cs](Replication/OperationRetrySample.cs) | Recovering a delete by ID and repeating it safely after someone creates a user with that key | MasterAndChild | Runs to the end |
| 18 | [Indexes/IndexSample.cs](Indexes/IndexSample.cs) | Finding entities through a named index: by its full key, by its leading fields, with a range, in reverse, in pages, and on a child; a key given as a number of another type and an Enum field searched by its integer | DynamicAccess, MasterAndChild | Runs to the end |
| 19 | [Indexes/UniqueIndexSample.cs](Indexes/UniqueIndexSample.cs) | A value that belongs to one entity only, two entities that exchange their values in one batch, and a login unique within its tenant, compared without case: reading the one account by tenant and login with `Get`, and finding all accounts of a tenant with `Find` | WriteBatch, Index | Runs to the end |
| 20 | [Indexes/SeveralConditionsSample.cs](Indexes/SeveralConditionsSample.cs) | Filtering orders by region and by any of several statuses, the latest first and a page at a time; which index to search and which to use as a condition; reading one user by login | View, Index, UniqueIndex | Runs to the end |
| 21 | [Indexes/CatalogSample.cs](Indexes/CatalogSample.cs) | Finding products by any member of their collections: by one of several barcodes, by the values of one characteristic, by a price in one currency and by the words typed, what an update of a collection changes, and a search box that finds products at every letter and says how many there are | NestedValues, PartialUpdate, SeveralConditions | Stops at the search box: a key by the beginning of a word and `Count` are not implemented yet |
| 22 | [Hosting/DependencyInjectionSample.cs](Hosting/DependencyInjectionSample.cs) | The database as a singleton of an application with dependency injection, opened and closed with it; several databases, each registered under its own key | BasicCrud | Runs to the end |
| 23 | [Hosting/PostgreSqlSample.cs](Hosting/PostgreSqlSample.cs) | Reopening a saved directory and confirming a write by ID | BasicCrud, OperationRetry | Skips when `LATTICE_SAMPLE_POSTGRES` is unset or blank |
| 24 | [Hosting/IdentitySample.cs](Hosting/IdentitySample.cs) | ASP.NET Core Identity with its users and roles in a Lattice database, passkeys included | DependencyInjection | Runs to the end |
| 25 | [Replication/AdvisoryLocksSample.cs](Replication/AdvisoryLocksSample.cs) | Coordinating a team update and a read on another node through a named lock | WriteBatch, MasterAndChild | The child reads both members and the master's exclusive try finds a reader |
| 26 | [Replication/ReconnectSample.cs](Replication/ReconnectSample.cs) | What a child does while its master is away, and how it comes back by itself, here with a new load of the database | MasterAndChild | Runs to the end |
