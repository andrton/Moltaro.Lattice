# The stores of ASP.NET Core Identity

How `Moltaro.Lattice.AspNet.Identity` keeps the data of ASP.NET Core Identity, and why, for a
developer of Lattice or of the package. How an application uses it is in the
[Identity guide](../guide/identity.md); this page does not repeat it. The code is in
`src/Moltaro.Lattice.AspNet.Identity`.

The package is a consumer of the database and adapts to it: what it would need and the
contract lacks is an open question, not a change made for it.

## What the package replaces

ASP.NET Core Identity is split into parts, and only one depends on Entity Framework:
`Microsoft.AspNetCore.Identity.EntityFrameworkCore`, the stores that keep everything in a
relational database. The package replaces that part. `UserManager`, `RoleManager`, the
validators, password hashing and the data classes, from `Microsoft.Extensions.Identity.Core` and
`Microsoft.Extensions.Identity.Stores`, stay as they are.

It has a user store with passkeys, a role store, a default declaration of the Identity data with
the check of a schema against it, and `AddLatticeStores` for dependency injection, with an optional
key of a database. Sign-in pages, cookies and tokens sit above the stores and are not touched, and
moving an application from a relational database is not offered.

**`ProtectPersonalData` is not supported.** The user store does not implement
`IProtectedUserStore<TUser>`, so `UserManager` throws `InvalidOperationException` when it is created
with that option: nothing is stored unprotected by mistake.

Microsoft's 112 specification tests of a store, as published for ASP.NET Core 10.0.15, are kept
unchanged in the [test project](../../src/Moltaro.Lattice.AspNet.Identity.Tests/Specification/README.md)
and pass. Six of them compare a user or a role read again with `Assert.Equal`, which holds only for a
store that returns one tracked object; the test classes there compare by `Id`.

## The stores

**The base classes do most of the work.** `UserStoreBase` and `RoleStoreBase` implement the store
interfaces, passwords, lockout, stamps, the authenticator key and recovery codes included, on top
of about thirty members that touch storage. The stores implement those. They also override
`SetTokenAsync` and `RemoveTokenAsync`. The base's `SetTokenAsync` finds a token, sets its `Value`
and expects Entity Framework to notice; a Lattice read returns a copy, so nothing would be written,
and an old recovery code would go on working. Both are overridden as well because the members under
them, `AddUserTokenAsync` and `RemoveUserTokenAsync`, are not given the user object whose changes a
token joins. Those, and the two other protected lookups that are not given the user object, throw
`UnreachableException`: the base calls them only from members the store overrides, or never. The
base has no passkey members; the user store implements `IUserPasskeyStore<TUser>` itself.

**Each kind of Identity data is an entity type,** not a collection inside the user. Each role,
claim, login, token and passkey is then found, and kept unique, by a key or an index, which a value
inside a collection cannot be. The user and the role are bound to the application's classes; the
others are records.

| Entity type | Primary key | Unique index | Other indexes |
| --- | --- | --- | --- |
| The user (default name `IdentityUser`) | User id | `ByNormalizedUserName` | `ByNormalizedEmail` |
| The role (default name `IdentityRole`) | Role id | `ByNormalizedName` | |
| `IdentityUserRole` | (user id, role id) | | `ByUser`; `ByRole` |
| `IdentityUserClaim` | Generated id | | `ByUser`; `ByClaim` (type, value) |
| `IdentityUserLogin` | (provider, provider key) | | `ByUser` |
| `IdentityUserToken` | (user id, provider, name) | | `ByUser` |
| `IdentityRoleClaim` | Generated id | | `ByRole` |
| `IdentityUserPasskey` | Credential id, as Base64Url text | | `ByUser` |

**Natural keys.** A membership, a login and a token are keyed by what makes them unique. Compared
with a generated id and a unique index, one of them is found and removed by its key, without a
search. `ByUser` stays on each, because a search goes through a declared index, not through a part
of a primary key. A claim has no natural key, so the store gives a new one a new `Guid`. A passkey's
credential id is binary, and a [Binary field is not a key](../decisions/schema-and-types.md), so it
is kept as Base64Url text.

**Uniqueness is kept by the database.** A store never reads first to see whether a value is free: it
writes, and the master refuses the write that would give a value a second owner. The store turns that
refusal into the Identity error for the case. A user without a user name, or a role without a name,
does not take part, because a unique index does not compare missing values. `ByNormalizedEmail` is
not unique by default; an application that sets `RequireUniqueEmail` declares it unique, and its
refusal becomes `DuplicateEmail`.

**Every lookup is a key or a named index.** Nothing is found by enumerating. A user or a role is
read by its name with `Get` on the unique index of the names, so a name that one batch moves to
another user is found throughout. An address is searched with `Find`, since several users can have
it. Only `Users` and
`Roles`, the `IQueryable` lists, read everything, each time they are enumerated.

## The kept changes

`UserManager` first tells the store of a change, for example with `AddToRoleAsync`, and then calls
`UpdateAsync`. If the store wrote the membership at once and the user then lost a race, Identity would
report a failure while the membership stayed. So the store keeps the change and writes it in one
batch with the user in `UpdateAsync` or `CreateAsync`; `DeleteAsync` drops them and writes the removal
of everything the user owns instead. The batch also closes races:
every change of what a user owns replaces the user, so a delete of the user that runs beside it fails
or wins as a whole, and one recovery code cannot be redeemed twice. The role store keeps the claims
of a role in the same way. `KeptChanges` holds the changes of one object, and `KeptChangesByObject`
finds them for an object.

**Kept for the object, not for its id.** A change belongs to the user or role object the application
passed, and is saved only with that object; another copy of the same user neither sees it nor writes
it. Kept by id, a change that a validator refused could be saved with a newer copy of the user and
make a redeemed recovery code valid again. The table compares by reference, also for a class that
overrides `Equals`, and does not keep an object alive. Under the object the changes are keyed by
entity type and primary key: a batch takes one operation per entity, so the last change of a record
is the one kept.

**Checked against the version it was based on.** The store remembers the `ConcurrencyStamp` the object
had at its first kept change. If the object holds another one at the save, because a second store
saved it or the application copied a newer version into it, the save is a concurrency failure
([Q105](../work/open-questions-answered.md#q105-may-an-application-put-the-current-version-into-an-outdated-user-that-has-a-kept-change)).
Without that check, this happened: a removal of a login is kept in one store; the same object is saved
through a second store, which removes the login; another user adds it; the first store then saves, and
deletes or takes over what is now the login of the other user. A login and a passkey need the check
most, because their keys do not name their owner. An object without kept changes is saved with the
version it holds.

**An insert of a user checks `BasedOnStored`.** An insert checks no version. `BasedOnStored` says that,
since nothing was kept, a stored login or passkey of the owner was changed (`KeptChanges.Change`) or a
stored record of the owner was removed (`KeptChanges.Remove`). A token or a claim written over a stored
one goes through `Put` and does not set it. An object with such changes belonged to a user that was
stored; if that user was deleted and the object is created again, a login or a passkey the changes
rest on may be somebody else's now. `CreateAsync` of the user store refuses it as a concurrency failure.

**The role store needs no such check.** A role keeps only its claims. An added claim has a new `Guid`
as its key, made by the store, and a removed one is a claim found under the role's id, whose key is
never given to another record. No kept change of a role can reach a record of another owner, so
`CreateAsync` of the role store checks nothing of the kind. Memberships are kept by the user store.

**The user or the role is the first operation of the batch.** A lost race is then reported as such,
whatever else the batch holds. A later operation refused because its key is taken becomes the
Identity error of its record when there is one: `UserAlreadyInRole` for a membership,
`LoginAlreadyAssociated` for a login. Without one, for a passkey for example, and for every other
failure, the refusal reaches the caller as the database reported it.

**How a change is written.** A membership, a login and a new passkey are inserted, so that a key
another owner has is refused. A token and a claim are written with an upsert: a token's key names its
owner and a claim's key is new, and the version of the user protects both. Adding a membership or a
login over its kept removal cancels the removal.

**A failed save drops the changes.** The changes are taken from the object before anything can end
the save. Identity reported the failure, so a later save does not write them. The same holds when the
outcome is unknown or the save is cancelled.

**A change sees the changes kept before it** for the same object
([Q104](../work/open-questions-answered.md#q104-does-a-change-of-a-user-see-the-changes-kept-before-it)).
A login or a claim that was added and never saved is removed or replaced like a stored one, and one
whose removal is kept is absent. Otherwise a removal of an unsaved login would find nothing to remove,
report success, and the save would store the login.

**A change can stay kept.** `UserManager` may report a failure without calling `UpdateAsync`: a user
validator refused, or `AddToRolesAsync` met a role the user already has. The store cannot see that,
and the next successful save of the same object writes the change, as the relational stores do. The
lookups by key that are given the user object see the kept changes, as there: a token, a membership
(`IsInRoleAsync`, `RemoveFromRoleAsync`) and `FindPasskeyAsync`. Lists and searches read the database
only: the claims, logins, roles and passkeys of a user, the users of a role or a claim, and the users
found by a login or a passkey.

### Passkeys

A passkey is kept and saved with its user, as a login is: `UserManager` calls `UpdateAsync` after it
adds, changes or removes one. Its key does not name its owner either.

- **A credential id of another user stays with that user.** The store adds the passkey as new and the
  save is refused with `DuplicateKey`, which Identity has no error for. The relational store finds a
  passkey by its credential id alone and updates it whoever owns it; this store does not.
- **A kept change never becomes a write over another user's passkey.** A passkey kept as new stays new
  when it is changed again. When a stored passkey of the user was changed, not only removed, the same
  object created again after the user was deleted is a concurrency failure, by `BasedOnStored`.
- **Removed and added again before the save,** a passkey is the stored one, updated: only the name,
  the sign count, `IsUserVerified` and `IsBackedUp` change, as if it had not been removed. The Entity
  Framework store saves a removal at once by default, so there the second add is a new passkey.
- **A new passkey takes its `CreatedAt` in UTC,** as the database keeps it, so a kept passkey reads
  as a stored one.

## Concurrency, copies and deleting

**Concurrency.** The schema declares `ConcurrencyStamp` as the
[version](../guide/schema.md#versions) of users and roles. The master compares it as it executes the
replace or the delete, and a stale one becomes Identity's concurrency failure. `SecurityStamp` stays an
ordinary field.

**A read returns a copy.** Two reads of one user give two objects; when both are changed and saved,
the second save is a concurrency failure. The relational stores return one tracked object. The store
keeps no map of objects to imitate that: such a map could return an object older than the database,
and the difference fails safely.

**Deleting.** A user is deleted with its memberships, claims, logins, tokens and passkeys, and a role
with its claims and memberships, in one batch, which has
[no limit of its own](../decisions/document-model.md#atomic-writebatch-within-one-database). The store
reads all of it first, so a read limit of the database ends the delete with `ReadLimitExceeded`, and
nothing is deleted.

## The schema belongs to the application

A Lattice database has one compiled schema, and the application compiles it. The package merges
nothing into it at run time.

- **The default.** `LatticeIdentitySchema.CreateDescriptor<TUser, TRole>()` returns the text of
  `identity.schema.json`, embedded in the package, with the user and the role bound to the
  application's classes. It is enough for a database that holds only the Identity data, with classes
  that add no stored properties. No content file is shipped: an application that needs its own schema
  saves that text and edits it, with other names for the user and role entity types, more fields, more
  indexes and entity types of its own.
- **The check.** `LatticeIdentitySchema.Validate<TUser, TRole>(schema)` compares a schema with the
  default declaration. The user and the role are found by their classes, the other entity types by
  name. Every field and index of the default must be there, with the same type, nullability and string
  comparison, the element of a list compared as a field is; so must the primary keys, with their fields
  in order, the versions, and the unique indexes as unique. The string storage of a field and the
  identities are the application's to choose
  ([Q4](../work/open-questions-answered.md#q4-what-does-the-identity-package-validate-in-the-new-descriptor-form)).
  More is allowed, except a field that is not nullable on a record entity type, which the stores could
  not fill, and a version of a record entity type that is a field of the default, whose value the
  database would replace. Less is refused with `InvalidSchema` and the list of everything found. The
  stores make the same check when they are created, because on a child the schema comes from the
  master.
- **Fixed names.** The names of the record entity types and of the indexes are fixed by the package.
  A settable property without a field is refused by the database when the class is first used, unless
  it is marked `[LatticeNotStored]`; `Validate` does not bind the classes.

## Decisions

The decisions the code relies on, beside the rules above:

- **By the owner, 14 November 2026:** each kind of Identity data is an entity type, not a collection
  inside the user; memberships, logins and tokens have natural keys; the schema belongs to the
  application.
- **By the planner of the package, 21 December 2026, approved by the owner with its plan on the same
  day:**
  - Keys are `String` only. An integer key needs ids that the database does not generate.
    `AddLatticeStores` throws `InvalidOperationException` for a class with another key.
  - The package carries no position between requests. An application on several nodes carries the
    position of its database from a response to the next request and waits for it before Identity
    runs, as the guide shows. A store has no place to carry it, and the wait covers the application's
    own data as well.
  - The default declaration reaches an application through `CreateDescriptor`, whose text can be
    saved; no content file is shipped.
  - Several users with one e-mail: `FindByEmailAsync` throws `InvalidOperationException` and never
    chooses one of them, because the caller may be resetting a password. `Validate` allows the index
    to be declared unique.
  - Passkeys are in the first version, because the first release has to contain their entity type:
    a durable store cannot change its schema yet.

## What the package needs from the database

Everything it needs works, except one thing: a write batch cannot check an entity it does not change
([Q103](../work/open-questions-answered.md#q103-should-a-write-batch-check-an-entity-it-does-not-change)).
The owner decided on 30 December 2026 that it will, and [S34C](../work/epic-1/sprints/s34c.md) adds it.
A user who joins a role while another caller deletes the role can keep a membership of a role that no
longer exists. Until then the role store deletes the memberships it finds with the role,
and every read skips a membership whose role is absent. What remains needs both the race and a role
created again under the old id; Identity gives every new role a new id, unless the application sets
one.

`Users` and `Roles` enumerate every entity of their type and copy each one, within the read limits of
the database.

## Measured

One run of the scenario `identity-reads` of `Moltaro.Lattice.Measurements`
([`IdentityReadsScenario`](../../src/Moltaro.Lattice.Measurements/Scenarios/Identity/IdentityReadsScenario.cs))
at `953fbe5c`, under the manifest `rented-arm64-1`, on 22 December 2026: one process, built in
Release, one caller, a rented ARM64 machine of 16 cores with nothing else running. 100,000 users, each
with a name, an e-mail, one external login and one of five roles, loaded through the store in 6.4 s.
A figure of this manifest is compared only with figures of the same manifest.

| Call of the store | p50 | p95 | p99 | Managed bytes per call |
| --- | --- | --- | --- | --- |
| `FindByIdAsync` | 4.84 µs | 6.28 µs | 7.24 µs | 1,000 |
| `FindByNameAsync` | 7.16 µs | 8.76 µs | 20.04 µs | 1,424 |
| `FindByLoginAsync` | 7.24 µs | 8.72 µs | 20.92 µs | 1,496 |
| `GetRolesAsync`, of a user read before | 8.48 µs | 10.40 µs | 24.84 µs | 1,507 |

Each over 1,000,000 calls after 100,000 of warm-up; the bytes over 100,000 more calls on the calling
thread. `FindByNameAsync` was a search by `Find` then; it is a read by `Get` now, which makes no
object for a search. Beside the code before it, on 31 December 2026 in six rounds, it took 8.5 µs a
call on average in place of 9.6, and 1,064 bytes.

- **A filter over `Users`**, `Users.Where(user => user.Email == email).ToList()`, which matches one user
  and reads all of them: 504 to 538 ms over 15 calls, a median of 513 ms, and 108,416,174 managed bytes
  per call.
- **The engine's bytes per user**, the difference of its counters before and after the users, each
  after a drain, so a user with its login, its membership and their index entries: 898.67 live and
  21.00 of class slack in the arena, 919.67 retained, and 66.84 in the primary index; three roots per
  user. The managed heap of the whole process grew by 363 bytes per user.
