# Epic 2: Storage for ASP.NET Core Identity

**Status:** the core delivers everything the stores need, a version declared in the schema
included ([S33F part 5](epic-1/sprints/s33f.md)). The package is a contract, and its stores are
not implemented. Whether this epic runs beside Epic 1 is the owner's decision · 21 December 2026 ·
follows [Epic 1](epic-1/README.md)

## Goal

A package in this repository, `Moltaro.Lattice.AspNet.Identity`, that lets a standard
ASP.NET Core Identity application keep its users and roles in a Lattice database.

The application keeps using `UserManager`, `SignInManager` and `RoleManager` unchanged. Only
the storage registration differs: `AddLatticeStores()` where an application would otherwise
call `AddEntityFrameworkStores`. The package is general: any application can use it, with
its own user and role classes and its own schema.

This is the first real consumer of the database.

**The package adapts to the database, not the reverse.** The scope of the engine is set by
its [accepted design](../design/planning-handoff.md): declared indexes, unique indexes,
collections, atomic write batches and durable persistence are part of the first milestone
whether or not this package uses them. This document says which of them the package relies
on. It does not narrow or extend the engine.

## Scope

**What is replaced.** ASP.NET Core Identity is split into parts, and only the last one
depends on Entity Framework. Checked against .NET 10.0.15:

| Part | Contains | Depends on Entity Framework |
| --- | --- | --- |
| `Microsoft.Extensions.Identity.Core` | `UserManager`, `RoleManager`, validators, password hashing, the store interfaces | No |
| `Microsoft.Extensions.Identity.Stores` | `IdentityUser`, `IdentityRole` and the related data classes; `UserStoreBase`, `RoleStoreBase` | No |
| `Microsoft.AspNetCore.Identity.EntityFrameworkCore` | The stores that keep everything in a relational database | Yes — this is the part the package replaces |

**Included:**

- A user store and a role store on `UserStoreBase` and `RoleStoreBase`.
- A default declaration of the Identity data, which the application may use as it is or
  change, and the check that the application's schema has what the stores need.
- Registration in dependency injection, including the choice of a database registered under a key.
- A sample and a test suite that checks the stores through `UserManager` and `RoleManager`.

**Not included:**

- Sign-in pages, tokens, cookies, OpenID Connect: these are above the stores and stay as they are.
- Passkeys, in the first version.
- Moving an existing application from a relational database to Lattice.
- Anything specific to one application.

## What exists

The contract of the package, in `src/Moltaro.Lattice.AspNet.Identity`:

| Part | State |
| --- | --- |
| `identity.schema.json` | The default declaration: seven entity types with their fields and indexes, five of the indexes unique |
| `LatticeIdentitySchema.CreateDescriptor<TUser, TRole>()` | Works: returns the default declaration bound to the application's classes |
| `LatticeIdentitySchema.Validate<TUser, TRole>(schema)` | Works: refuses a schema that lacks an entity type, a field or an index, and lists everything it found |
| `AddLatticeStores(key)` on the Identity builder | Works: the stores are registered and resolved, for the default database or the one registered under the key; the schema of that database is checked when a store is created |
| `LatticeUserStore`, `LatticeRoleStore` | Declared on the base classes; every operation throws `NotSupportedException` and names, in a comment, what it will do in the database |
| Tests | 15 run and pass; 15 scenarios through `UserManager` and `RoleManager` are written and skipped |
| Microsoft's specification tests | In the repository, as published for ASP.NET Core 10.0.15: 112 tests, connected to the Lattice stores by `LatticeSpecificationTests` and skipped |
| Sample | Written; stops at the first store operation |

## Design

**The base classes do most of the work.** `UserStoreBase` implements every store interface —
passwords, lockout, stamps, the authenticator key, recovery codes — on top of about thirty
members that touch storage. The package implements only those. They work in terms of the
data classes that come with Identity: a user, a role, a role of a user, a claim, a login, a
token. The application's user class derives from `IdentityUser<string>` and needs nothing
from Lattice.

**Each of those is an entity type.** The user and the role are bound to the application's
classes; the rest are records.

| Entity type | Primary key | Unique index | Other indexes |
| --- | --- | --- | --- |
| The user (default name `IdentityUser`) | User id | `ByNormalizedUserName` | `ByNormalizedEmail` |
| The role (default name `IdentityRole`) | Role id | `ByNormalizedName` | |
| `IdentityUserRole` | Generated id | `ByUserAndRole` (user id, role id) | `ByRole` |
| `IdentityUserClaim` | Generated id | | `ByUser`; `ByClaim` (type, value) |
| `IdentityUserLogin` | Generated id | `ByProviderAndKey` (provider, provider key) | `ByUser` |
| `IdentityUserToken` | Generated id | `ByUserProviderAndName` (user id, provider, name) | |
| `IdentityRoleClaim` | Generated id | | `ByRole` |

An index on several fields also finds by its leading fields, so `ByUserAndRole` lists the
roles of a user and `ByUserProviderAndName` lists the tokens of a user.

**Uniqueness is kept by the database.** User names, role names, external logins, the
membership of a user in a role and the name of a token are unique because the schema
declares a [unique index](../decisions/unique-indexes.md) for each. A store never reads
first to see whether a value is free: it writes, and the master refuses the write that
would give a value a second owner. The store turns that refusal into the Identity error
for the case, such as a duplicate user name. A user without a user name, or a role
without a name, does not take part: a unique index does not compare missing values.

**Every lookup is a key or a named index.** A user by name, a user by external login and
a role by name are one search through a unique index. Nothing is found by enumerating.

**A change of several entities is one write batch.** Deleting a user removes the user and
its roles, claims, logins and tokens, either all or none. Adding or replacing several
claims is one batch. By decision O18 of Epic 1 a batch has no limit of its own, so a user
is deleted in one step however many belongings it has; a batch that the master cannot
hold is refused as a whole, and the store reports that and does not delete in parts.

**Concurrency.** A schema declares a version since [S33F part 5](epic-1/sprints/s33f.md)
(`"Version": "ConcurrencyStamp"`, see the [schema guide](../guide/schema.md#versions)).
`identity.schema.json` and the schema of the tests still declare `ConcurrencyStamp` as an
ordinary field, and `LatticeIdentitySchema.Validate` does not require a version; stage 2
changes all three. The schema declares `ConcurrencyStamp` as the version of users and roles,
a `String` that the database fills with the revision on read. Saving a user replaces the
entity, and the master compares the stamp in the copy with the current revision in the same
write. A stale stamp fails with `RevisionConflict`,
which the store reports as the concurrency error; on success the copy carries the new
stamp. `SecurityStamp` stays an ordinary field.

**Decided on 14 November 2026: separate entity types, not one entity per user with
collections inside.** Each role, claim, login and token of a user is found and made unique
by an index, which a value inside a collection cannot be in the first milestone, and the
Identity base classes already work in these terms.

### The schema belongs to the application

**Decided on 14 November 2026.** A Lattice database has one compiled schema, and the
application compiles it. The package does not merge anything into it at run time.

- **The default.** `identity.schema.json` in the package sources declares the seven entity
  types. `LatticeIdentitySchema.CreateDescriptor<TUser, TRole>()` returns the same text
  with the user and the role bound to the application's classes. It is enough for a
  database that holds only the Identity data, with classes that add no stored properties.
- **The application's own.** An application whose user or role class has properties of its
  own, or which keeps other data in the same database, saves the default as its schema
  file and edits it: other names for the user and role entity types, more fields, more
  indexes, its own entity types next to the Identity ones. A property is stored only when
  the schema declares a field for it.
- **The check.** `LatticeIdentitySchema.Validate<TUser, TRole>(schema)` compares a schema
  with the default declaration. The user and the role are found by their classes, the
  other entity types by name. Every field and index of the default must be there, with the
  same type, nullability and string comparison; the string storage of a field and the
  identities are the application's to choose. That is the owner's answer of 14 November
  2026 to Q4 of the [open questions](open-questions-answered.md); today the check compares type
  and nullability, and the comparison is added in this epic. A unique index must be
  unique. More is allowed, less is refused with
  `InvalidSchema` and the list of what is missing. The stores make the same check when
  they are created, because on a child the schema comes from the master.

The names of the five record entity types and of the indexes are fixed by the package.
Making them configurable is not planned until an application needs it.

## What the package needs from the database

| # | Requirement | Needed for | State in the core |
| --- | --- | --- | --- |
| R1 | A unique index, on one field or several, enforced by the master on every write | User names, role names, external logins, memberships, token names; one user per name under concurrent registration | **Works**: declared in the schema, enforced by the master on every write and reported as `UniqueConstraintViolation` |
| R2 | Search through a declared index, by equality on all or on the leading fields | Every lookup that is not by primary key | **Works**: `Index(name)` with `Find`, by equality on up to four leading fields |
| R3 | Fields that hold collections | — | Not used by this package. Part of the engine scope regardless |
| R4 | Find entities by a value inside one of their collections | — | Not used by this package. Outside the first engine milestone |
| R5 | A .NET class bound to an entity type may take its properties from a base class in another assembly and add its own | The application's user class derives from `IdentityUser<string>` | **Works**; covered by tests |
| R6 | The application supplies one complete schema; the package provides a default and validates what it is given | A custom user class; Identity data next to the application's own | **Works**, in the package: see [above](#the-schema-belongs-to-the-application). The core needs nothing for it |
| R7 | Durable persistence | Users and roles survive a restart | **Works**: a durable master in PostgreSQL survives a restart |
| R8 | A write that succeeds only if the entity still has the revision that was read | Optimistic concurrency | **Works** |
| R9 | Keys of type String and Guid. Fields of type String, Boolean, Int32, nullable DateTimeOffset | The fields of the Identity data classes | **Works** |
| R10 | Several databases in one application, each obtainable by name from dependency injection | Identity data in a database of its own | **Works** |
| R11 | Enumerating all entities of a type, within a budget | `IQueryable` over users and roles, for administrative lists | **Works**: `Enumerate`, within the read limits of the options; cost to be measured at 100,000 users. `Users` and `Roles` will be LINQ to objects over it: every `Where` will copy every entity, and the asynchronous operators of Entity Framework, such as `ToListAsync`, will not apply; the guide of the package will say so |
| R12 | A write submitted through a child completes when that child has applied it, and related operations can require a position | An application on a replica creates a user and reads it back | **Works**: a write through a child returns once the child has applied it; on another node, `WaitForPositionAsync` with the `Position` of the write makes the reads after it see that write |
| R13 | A write batch: several inserts, replaces and deletes, also of different entity types, with their conditions, applied atomically at one position | Deleting a user or a role with what belongs to it; several claims at once | **Works**: `ILatticeWriteBatch` |

R1, R2, R7 and R13 are delivered by [Epic 1](epic-1/README.md), and their tests run in
`Moltaro.Lattice.Tests` and `Moltaro.Lattice.PostgreSql.Tests`. What stands between the
package and working stores is the stores themselves.

**Not required by this epic:** a query language, joins, sorting or paging inside the
database; referential integrity between entities; notifications about changes;
participation in transactions of another database. Notifications about changes are a
requirement of [Epic 3](epic-3-after-the-first-milestone.md).

## Acceptance

1. **The skipped tests pass.** The scenarios in `Moltaro.Lattice.AspNet.Identity.Tests` are
   the first statement of the behavior.
2. **Reference behavior.** The stores also pass Microsoft's Identity specification tests.
   The suite is not published as a current NuGet package (the latest on nuget.org is
   5.0.17), so its source is kept in this repository unchanged, in
   [the test project](../../src/Moltaro.Lattice.AspNet.Identity.Tests/Specification/README.md),
   and `LatticeSpecificationTests` runs it against the Lattice stores. A test that the
   stores cannot pass for a stated reason is listed here with that reason; none is known.
3. **The sample runs to the end.**
4. **Uniqueness under concurrency.** Registering the same user name from many callers at
   once creates exactly one user. Adding the same external login to two users at once
   gives it to one of them.
5. **Concurrency.** Two updates based on the same copy of a user: one succeeds, the other
   gets a concurrency error.
6. **A custom schema.** The tests run on a schema the application edited: its own user
   class with its own fields, and its own entity type in the same database.
7. **Release only:** the data survives a restart of the application.
8. **Release only: the guide of the package says where its secrets travel.** Password
   hashes, security stamps, authenticator keys and recovery codes are stored data, so every
   child holds them, and they cross the replication port. That port has no authentication
   and no TLS ([replication and hosting](../decisions/replication-and-hosting.md)). The guide
   says to keep the Identity data on a master alone, or to run children only on a network
   trusted as the database is.

## Open questions

1. **When does a pending change reach the database?** Decided by the planner on 21 December
   2026, after [the review of that day](epic-1/decisions.md#the-review-of-21-december-2026):
   the store collects the changes and writes them with the user in one batch, in
   `UpdateAsync`. This is a matter of correctness. `UserManager.AddToRoleAsync` calls the
   store and then `UpdateUserAsync`. If the role were written at once and the user's replace
   then lost a race, Identity would report a failure while the role stayed. The same holds
   for claims, logins and tokens. The relational stores roll both back.
2. **Which key types does the first version support?** String now. Guid costs little.
   Integer keys need generated ids, which the database does not provide.
3. **How does the store carry a position between requests (R12)?** A write through a child is
   visible on that child at once. A following request can land on another node; there the
   reads wait with `WaitForPositionAsync` for the `Position` of the last write, and
   Identity's store interfaces have no place to pass that position. The options are a store
   that keeps the position of its last write for its lifetime (one web request) and waits for
   it before a read, or an application that waits for it from its request context before it
   calls the store. The host has to carry the position from a response to the next request
   either way. Two requests in parallel give two positions, and an application cannot tell
   today which is later, because `LatticePosition` exposes no order. Choosing the later of
   two positions within one history is part of this answer.
4. **What does deleting a user with many belongings do?** Answered by decision O18 of
   Epic 1: a batch has no limit of its own, so the user and all it owns are one batch. A
   batch the master cannot hold is refused as a whole and the store reports that; it never
   deletes in several acknowledged steps.
5. **How does the default declaration reach an application that installs the package?**
   Today it is a file in the sources and a method that returns its text. It can also be
   shipped as a content file of the package.
6. **Natural keys for the five record entity types?** Composite primary keys exist since
   [S25K](epic-1/sprints/s25k.md). Keying a role of a user by (user, role), a login by
   (provider, key) and a token by (user, provider, name) removes a generated id and one
   unique index per type. Removing a role, a login or a token then becomes a delete by key
   with no read first. This is the uniqueness from primary keys that the owner chose on
   14 November 2026, before composite keys existed. Recommended for stage 2; until then the
   table above stands.
7. **Several users with one e-mail.** `ByNormalizedEmail` is not unique, so
   `FindByEmailAsync` can meet two users. Its behavior in that case is stated in stage 2,
   as the relational store's is. An application that sets `RequireUniqueEmail` declares the
   index unique, which `Validate` allows.

## Stages

1. Done: the core delivers the index search (R2), unique indexes (R1) and the write batch
   (R13); see [Epic 1](epic-1/README.md).
2. The user by itself: create, read, update with the concurrency check, delete; passwords,
   lockout, stamps.
3. Everything that belongs to a user: roles, claims, logins, tokens, the authenticator key
   and recovery codes. The role store with role claims.
4. The specification tests pass. Measure R11.
5. Release. Durable persistence (R7) is delivered by Epic 1.
