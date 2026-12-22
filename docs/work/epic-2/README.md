# Epic 2: Storage for ASP.NET Core Identity

**Status:** approved by the owner on 21 December 2026, S01, S02 and S03 done, the
[architect's review](../process.md#the-architects-review) of the package carried out in
[S03R](sprints/s03r.md); the close of the epic remains · runs beside [Epic 1](../epic-1/README.md) by the [rules below](#beside-epic-1). The core
delivers everything the stores need. The user store and the role store work on a master, through a
child and after a restart in PostgreSQL, passkeys included; the package is packable and has a
[guide](../../guide/identity.md).

## Goal

A package in this repository, `Moltaro.Lattice.AspNet.Identity`, that lets a standard
ASP.NET Core Identity application keep its users and roles in a Lattice database.

The application keeps using `UserManager`, `SignInManager` and `RoleManager` unchanged. Only
the storage registration differs: `AddLatticeStores()` where an application would otherwise
call `AddEntityFrameworkStores`. The package is general: any application can use it, with
its own user and role classes and its own schema.

This is the first real consumer of the database. **The package adapts to the database, not the
reverse.** What it finds missing in the contract is reported as a question and is not built here.

## Scope

**What is replaced.** ASP.NET Core Identity is split into parts, and only the last one
depends on Entity Framework:

| Part | Contains | Depends on Entity Framework |
| --- | --- | --- |
| `Microsoft.Extensions.Identity.Core` | `UserManager`, `RoleManager`, validators, password hashing, the store interfaces | No |
| `Microsoft.Extensions.Identity.Stores` | `IdentityUser`, `IdentityRole` and the related data classes; `UserStoreBase`, `RoleStoreBase` | No |
| `Microsoft.AspNetCore.Identity.EntityFrameworkCore` | The stores that keep everything in a relational database | Yes — this is the part the package replaces |

**Included:**

- A user store and a role store on `UserStoreBase` and `RoleStoreBase`, with string keys.
- Passkeys ([S02](sprints/s02.md)). The first plan left them out. Microsoft's current project
  template with individual accounts uses them, four of its specification tests require them, and
  they add an entity type. A durable store cannot change its schema until
  [S37](../epic-1/sprints/s37.md), so they come before the first release.
- A default declaration of the Identity data, which the application may use as it is or
  change, and the check that the application's schema has what the stores need.
- Registration in dependency injection, including the choice of a database registered under a key.
- A sample, a guide, and a test suite that checks the stores through `UserManager` and `RoleManager`.

**Not included:**

- Sign-in pages, tokens, cookies, OpenID Connect: these are above the stores and stay as they are.
- Encrypting personal data inside the store (`ProtectPersonalData`). `UserManager` refuses the
  option at once with a store that does not support it, so nothing is stored unprotected by mistake.
- Moving an existing application from a relational database to Lattice.
- Anything specific to one application, and any change of the engine or of the core contract.

## What exists

The package, in `src/Moltaro.Lattice.AspNet.Identity`, since [S01](sprints/s01.md), [S02](sprints/s02.md)
and [S03](sprints/s03.md):

| Part | State |
| --- | --- |
| `identity.schema.json` | The default declaration of the [design below](#design): eight entity types |
| `LatticeIdentitySchema.CreateDescriptor<TUser, TRole>()` | Returns the default declaration bound to the application's classes |
| `LatticeIdentitySchema.Validate<TUser, TRole>(schema)` | Refuses a schema the stores cannot work with, and lists everything it found |
| `AddLatticeStores(key)` on the Identity builder | Registers the stores for the default database or the one registered under the key; the schema of that database is checked when a store is created |
| `LatticeUserStore`, `LatticeRoleStore` | Work on a master and through a child, with the same results and errors; a user signs in after a restart of a master in PostgreSQL |
| Passkeys | Added, renamed, used and removed through `UserManager`; a credential id of another user stays with it, and the save is `DuplicateKey` |
| Microsoft's specification tests | In the repository, as published for ASP.NET Core 10.0.15: 112 tests, all of which pass |
| Sample | Runs to the end |
| Guide | [ASP.NET Core Identity](../../guide/identity.md): from an empty project to a signed-in user, durable users, several servers |
| Measured | [The figures of S03](sprints/s03.md#measured), at 100,000 users on a rented ARM64 machine |
| Package | Packable, with the core library and `Microsoft.Extensions.Identity.Stores` as its only dependencies; published with the other packages from the first release, which is the owner's |

### What a trial of the stores showed

On 21 December 2026 the planner wrote throwaway stores against the public contract of `df3613a1`,
to check the contract before the plan. They are not kept. They ran on a MemoryOnly master, and one
scenario through a child.

- **The contract is enough.** With the design below, the 15 scenarios and 108 of Microsoft's 112
  tests passed. The other four need passkeys. The engine was not changed.
- **A token changed in place is lost.** `UserStoreBase.SetTokenAsync` finds a token, sets its
  `Value` and expects Entity Framework to notice. A Lattice read returns a copy, so nothing is
  written: an old recovery code went on working. The store has to override that member.
- **A kept change belongs to the object it was made with.** The first trial kept changes by user id.
  The review of this plan found that a refused change could then be saved with a newer copy of the
  user, and make a redeemed recovery code valid again. Kept by object, both cases tried are safe.
- **Six of Microsoft's tests compare users and roles by reference**, which holds only for a store
  that returns one tracked object. They pass when the test's own classes compare by `Id`.
- **A role deleted while a user joins it leaves a membership without a role.** A write batch cannot
  check an entity it does not change: [Q103](../open-questions.md).
- **Listing is a scan.** `Users.Count(filter)` over 100,000 users took 0.5 to 2 s and allocated
  120 MB, and `FindByNameAsync` through `UserManager` took 8 to 31 µs and 1.8 KB, on a loaded
  workstation. These give a direction only; [S03](sprints/s03.md#measured) measured them.

## Design

**The base classes do most of the work.** `UserStoreBase` implements the store interfaces —
passwords, lockout, stamps, the authenticator key, recovery codes — on top of about thirty
members that touch storage. The package implements those, and overrides `SetTokenAsync` and
`RemoveTokenAsync`: the first for the reason above, both because the members under them are not given
the user. The application's user class derives from `IdentityUser<string>` and needs nothing
from Lattice.

**Each kind of Identity data is an entity type,** not a collection inside the user (decided on
14 November 2026): each role, claim, login and token is found, and made unique, by a key or an index,
which a value inside a collection cannot be. The user and the role are bound to the application's
classes; the rest are records.

| Entity type | Primary key | Unique index | Other indexes |
| --- | --- | --- | --- |
| The user (default name `IdentityUser`) | User id | `ByNormalizedUserName` | `ByNormalizedEmail` |
| The role (default name `IdentityRole`) | Role id | `ByNormalizedName` | |
| `IdentityUserRole` | (user id, role id) | | `ByUser`; `ByRole` |
| `IdentityUserClaim` | Generated id | | `ByUser`; `ByClaim` (type, value) |
| `IdentityUserLogin` | (provider, provider key) | | `ByUser` |
| `IdentityUserToken` | (user id, provider, name) | | `ByUser` |
| `IdentityRoleClaim` | Generated id | | `ByRole` |
| `IdentityUserPasskey`, from [S02](sprints/s02.md) | Credential id, as text | | `ByUser` |

A membership, a login and a token are keyed by what makes them unique, as the owner chose on
14 November 2026; composite keys exist since [S25K](../epic-1/sprints/s25k.md). Compared with a
generated id and a unique index, one of them is found and removed by its key, without a search.
`ByUser` stays on each: a search goes through a declared index, not through a part of a primary key.

**Uniqueness is kept by the database.** A store never reads first to see whether a value is
free: it writes, and the master refuses the write that would give a value a second owner. The
store turns that refusal into the Identity error for the case. A user without a user name, or a
role without a name, does not take part: a unique index does not compare missing values.

**Every lookup is a key or a named index.** Nothing is found by enumerating. Only `Users` and
`Roles`, the `IQueryable` lists, read everything.

**A user or a role is saved in one batch with what was changed for it.** `UserManager` first calls
the store, for example `AddToRoleAsync`, and then `UpdateAsync`. The store keeps the change and
writes it with the user in `UpdateAsync`. If the role were written at once and the user then lost a
race, Identity would report a failure while the role stayed. The batch also closes races: every
change of what a user owns replaces the user, so a delete of the user that runs beside it fails or
wins as a whole, and one recovery code cannot be redeemed twice.

- **A change is kept for the object it was made with,** the user or the role as the application passed
  it, and is saved only with that object. Another copy of the same user neither sees it nor writes it.
- **It is always checked against the version it was based on.** The store remembers the version the
  object had at the first kept change. If the object holds another one at the save, because a second
  store saved it or the application replaced it, the save is a concurrency error
  ([Q105](../open-questions-answered.md)). An insert checks no version, so a user object for which a
  stored record was removed is refused in the same way when it is created again.
- **The user or the role is the first operation of the batch.** A lost race is then reported as such,
  whatever else the batch holds.
- **A failed save drops the changes:** Identity reported the failure, so a later save does not write
  them. The same holds when the outcome is unknown or the save is cancelled.
- **A change sees the changes kept before it** for the same object: a login that was added and never
  saved can be removed again ([Q104](../open-questions-answered.md)).
- **A change can stay kept.** `UserManager` may report a failure without calling `UpdateAsync`: a user
  validator refused, or `AddToRolesAsync` met a role the user already has. The store cannot see that,
  and the next successful save of the same object writes the change. The relational stores do the same.
  The lookups of a token and of a membership by key see the kept change, as there. The guide gives the
  one way that drops a change of any kind: read the user again and go on with the new copy.

**Concurrency.** The schema declares `ConcurrencyStamp` as the
[version](../../guide/schema.md#versions) of users and roles. The master compares it as it executes
the replace or the delete, and a stale one is Identity's concurrency error. `SecurityStamp` stays an
ordinary field.

**A read returns a copy, also here.** Two reads of one user in one request give two objects. When
both are changed and saved, the second save is a concurrency error. The relational stores return one
tracked object. The store keeps no map of objects to imitate that: it could return an object older
than the database, and the difference fails safely. The guide states it.

**Deleting.** A user is deleted with its roles, claims, logins, tokens and passkeys, in one batch
without a limit of its own (decision O18 of Epic 1). A role is deleted with its claims and its
memberships.

### The schema belongs to the application

**Decided on 14 November 2026.** A Lattice database has one compiled schema, and the
application compiles it. The package does not merge anything into it at run time.

- **The default.** `LatticeIdentitySchema.CreateDescriptor<TUser, TRole>()` returns the text of
  `identity.schema.json` with the user and the role bound to the application's classes. It is
  enough for a database that holds only the Identity data, with classes that add no stored
  properties.
- **The application's own.** An application whose user or role class has properties of its
  own, or which keeps other data in the same database, saves the default as its schema
  file and edits it: other names for the user and role entity types, more fields, more
  indexes, its own entity types next to the Identity ones. A settable property without a field is
  refused by the database, unless it is marked `[LatticeNotStored]`.
- **The check.** `LatticeIdentitySchema.Validate<TUser, TRole>(schema)` compares a schema
  with the default declaration. The user and the role are found by their classes, the
  other entity types by name. Every field and index of the default must be there, with the
  same type, nullability and string comparison, and so must the primary keys and the versions. The
  string storage of a field and the identities are the application's to choose. A unique index must be
  unique. More is allowed, except a field that is not nullable on a record entity type, which the stores
  could not fill; less is refused with `InvalidSchema` and the list of what is missing. The stores make the same
  check when they are created, because on a child the schema comes from the master.

The names of the record entity types and of the indexes are fixed by the package.

## What the package needs from the database

| # | Requirement | Needed for | State in the core |
| --- | --- | --- | --- |
| R1 | A unique index, enforced by the master on every write | User names and role names | **Works** |
| R2 | Search through a declared index, by equality on all or on the leading fields | Every lookup that is not by primary key | **Works** |
| R3 | Fields that hold collections | The transports of a passkey | **Works** |
| R4 | Find entities by a value inside one of their collections | — | Not used by this package |
| R5 | A .NET class bound to an entity type may take its properties from a base class in another assembly and add its own | The application's user class | **Works** |
| R6 | The application supplies one complete schema; the package provides a default and validates what it is given | A custom user class; other data in the same database | **Works**, in the package |
| R7 | Durable persistence | Users and roles survive a restart | **Works** |
| R8 | A write that succeeds only if the entity still has the version that was read | Optimistic concurrency | **Works** |
| R9 | Keys of type String and Guid, alone or composite. Fields of type String, Boolean, Int32, nullable DateTimeOffset; for a passkey also UInt32 and Binary | The Identity data | **Works** |
| R10 | Several databases in one application, each obtainable by key from dependency injection | Identity data in a database of its own | **Works** |
| R11 | Enumerating all entities of a type | `IQueryable` over users and roles | **Works**, within the read limits of the options; it copies every entity: about half a second and 108 MB a filter at 100,000 users ([S03](sprints/s03.md#measured)) |
| R12 | A write submitted through a child completes when that child has applied it, and a later read can wait for a position | An application on a replica creates a user and reads it back | **Works** |
| R13 | A write batch over several entity types, applied atomically | Saving and deleting a user or a role with what belongs to it | **Works** |
| R14 | A batch that checks an entity it does not change | A role deleted while a user joins it | **Missing**. **Should**: [Q103](../open-questions.md), with the workaround there |

**Not required by this epic:** a query language, joins, sorting or paging inside the
database; referential integrity between entities; notifications about changes;
participation in transactions of another database.

## Acceptance

1. **The skipped scenarios pass**, with their assertions unchanged.
2. **Reference behavior.** The stores pass all 112 of Microsoft's Identity specification tests,
   whose source is kept unchanged in
   [the test project](../../../src/Moltaro.Lattice.AspNet.Identity.Tests/Specification/README.md).
   The user and role classes that `LatticeSpecificationTests` supplies compare by `Id`, because six
   tests compare a user or a role that was read again with `Assert.Equal`, and a Lattice read
   returns a copy.
3. **The sample runs to the end.**
4. **Uniqueness under concurrency.** Registering the same user name from many callers at
   once creates exactly one user. Adding the same external login to two users at once
   gives it to one of them.
5. **Concurrency.** Two updates based on the same copy of a user: one succeeds, the other
   gets a concurrency error, and nothing that was changed for the user with it is stored.
6. **A custom schema.** The scenarios run on a schema the application edited: its own user
   class with its own fields, and its own entity type in the same database.
7. **Through a child,** the stores give the same results and the same errors.
8. **Release:** the data survives a restart of the application on PostgreSQL.
9. **Release: the guide says where the secrets travel.** Password hashes, security stamps,
   authenticator keys and recovery codes are stored data, so every child holds them, and they cross
   the [replication port](../../guide/replication.md#security-of-the-replication-port), which has no
   authentication and no TLS. The guide says to keep the Identity data on a master alone, or to run
   children only on a network trusted as the database is.

## Sprints

Each has a brief. The trial removed the unknowns that would order them otherwise, so the first
sprint builds one result end to end: an application registers, signs in and administers its users.

| Sprint | Result | Track | Status |
| --- | --- | --- | --- |
| [S01](sprints/s01.md) | The user store and the role store work | Full | Done, 21 December 2026 |
| [S02](sprints/s02.md) | Passkeys; all of Microsoft's tests pass | Full | Done, 22 December 2026 |
| [S03](sprints/s03.md) | Children, restart, measurement, guide and package | Full | Done, 22 December 2026 |
| [S03R](sprints/s03r.md) | The refactoring the architect's review named | Refactoring | Done, 22 December 2026 |

The three sprints are one stage. The [architect's review](../process.md#the-architects-review) of the
package ran once, after S03; its list is in the
[refactoring archive](../refactoring-archive.md#architects-review-of-epic-2-after-s03-22-december-2026). No sprint changes a guarantee of the engine, so none has a breaker. The implementer and the
reviewer work at high, by the [table of roles](../process.md#models-and-effort-by-role).

### Beside Epic 1

- **Its own worktree and branches**, `epic-2/sprint-NN-name`, cut from `main`. One sprint of this epic at a
  time, beside the one of Epic 1.
- **What it may touch:** `Moltaro.Lattice.AspNet.Identity`, its tests, the Identity sample, the
  documents of this epic, and what a brief names. Never the engine, the core library or a provider.
- **A gap in the contract** goes to the [open questions](../open-questions.md) with a test or an
  example, and the planner of Epic 1 places it. The sprint goes on without it, or stops if it cannot.
- **Merges.** Whoever merges second first merges `main` into the branch and waits for CI again. A
  red `main` stops both epics.
- **The workstation.** The coordinator runs the build, the format check, the tests of the package and
  the samples there. It leaves the full suite to the four jobs of CI, so that it does not load a machine
  on which Epic 1 tests or measures. This departs from [step 3 of a sprint](../process.md#a-sprint-on-the-full-track),
  for this epic only; the owner approved it with this plan.
- **The rented ARM64 machine** is used once, in S03, in a queue agreed with the coordinator of
  Epic 1. It never runs beside a queue of Epic 1.

### What this epic does not wait for, and a production system does

The package can be built, merged and tried on `main` as it is. Before an application relies on it,
Epic 1 owes: waits that end ([S33S](../epic-1/sprints/s33s.md), [S33E](../epic-1/sprints/s33e.md)),
a node that reconnects ([S34](../epic-1/sprints/s34.md)), and a change of the schema of an existing
store ([S37](../epic-1/sprints/s37.md)). Until S37, an application that adds a property to its user
class cannot keep its durable store.

## Decisions of the owner

**The coordinator pushes and merges closed sprints.** On 21 December 2026 the owner gave the standing
permission of [branches and releases](../branches.md#who-does-what) for this whole epic, on the terms
of decision O14 of [Epic 1](../epic-1/decisions.md). It covers the pull request of this plan as well.

## Decisions of the planner

Taken on 21 December 2026 with this plan. The owner approved them with it on the same day.

1. **When a pending change is written:** with the user, in one batch, as
   [the design](#design) says.
2. **Key types:** `String` only. An integer key needs ids that the database does not generate.
3. **A position between requests:** the package does nothing. An application on several nodes carries
   the `Position` of its database from a response to the next request, protected as
   [the reading guide](../../guide/reading.md#reading-your-own-writes) requires, and waits for it with `WaitForPositionAsync`
   before Identity runs in the next request. The guide of S03 shows it. A store has no place to carry
   it, and the wait covers the application's own data as well.
4. **The default declaration** reaches an application through `CreateDescriptor`, whose text can be
   saved. No content file is shipped.
5. **Natural keys** for memberships, logins and tokens.
6. **Several users with one e-mail:** `FindByEmailAsync` throws `InvalidOperationException` and never
   chooses one of them, because the caller may be resetting a password. An application that sets
   `RequireUniqueEmail` declares the index unique, which `Validate` allows.
7. **Passkeys** are in the first version.
