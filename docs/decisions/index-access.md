# Direct index access for the first production milestone

**Accepted on 14 November 2026: option A, explicit declared-index access.** The scope requires single-field
and composite secondary indexes but excludes OQL from the first production milestone.
The main workload is users, groups, roles and settings with 5–10 child replicas.
See [workload and scope](../design/performance-requirements.md#accepted-primary-workload-and-first-milestone-access-scope).

Index structures, schema-defined field comparison, index maintenance and local
reconstruction are already accepted. This decision concerns the facade, not choosing
different containers or reopening index ownership. No facade code is changed here.

## Selected: explicit declared-index access

Resolve an index declared for the entity type, by its schema name/identity or a typed
handle bound to that definition. Submit structured key values and bounds directly.
The engine knows which physical index to use; it does not parse OQL or optimize an
arbitrary predicate. Both typed objects and dynamic records use the same contract.

The public contract declares this access as `ILatticeIndex`, `IndexKey`, `IndexBound` and
`LatticeFindOptions`, and the engine implements the search behind it. The calls below show the shape.
The owner had them brought in line with the amendment of 18 December 2026 below on
21 December 2026:

```csharp
users.Index("ByEmail").Find(IndexKey.Equal(email));

settings.Index("BySectionAndName").Find(IndexKey.Equal("mail", "sender"));
```

**Amended on 18 December 2026:** there is no session object; see
[session-consistency.md#no-session-object-amended-on-18-december-2026](session-consistency.md#no-session-object-amended-on-18-december-2026).
A search is synchronous, `Find(key)` or `Find(key, findOptions)`, and its options carry no position:
an application that depends on a write waits once with `WaitForPositionAsync` before it.

The first index covers Email. The second covers the ordered pair (Section, Name).
Named or typed handles can be resolved once and reused.

**Searching by a composite reference, the owner, 13 December 2026.**
The reference counts as one search field. Capturing a fresh non-null
composite reference in `IndexKey.Equal` or either `IndexBound` endpoint
may box the immutable `PrimaryKey` once in the existing object slot,
at most one object and 144 managed bytes per value. No part is boxed
separately. A typed null, a value already boxed, binding and reuse
require no further capture. This leaves scalar searches and direct
primary-key lookups unchanged. See [X8](../work/exceptions.md#x8-capturing-a-composite-reference).

First-milestone capability set:

- Equality over the full key of a single-field or composite index.
- Equality over leading fields of a composite key, followed where requested by a
  range on the next field, with explicit inclusive/exclusive bounds. This is key-field
  prefix matching, not an implicit string StartsWith/LIKE operator.
- Forward/reverse traversal in the declared index order, using existing comparison,
  null-order and tie rules. No hidden primary-key tie breaker or stored-list reordering.
- Existing Limit/Offset and execution/memory budgets, without eager materialization
  of all matches. Exact page/iterator/result signatures await facade integration.
- The accepted consistency context (`MinPosition`, finite waiting and response token),
  with no-copy access protected only after consistency waiting has completed. An
  explicit [position wait](session-consistency.md#explicit-local-position-wait)
  can precede indexed reads; the following access retains the dependency in its
  options or request context and revalidates current readiness/history.

  **Amended on 18 December 2026:** there is no session object; see
  [session-consistency.md#no-session-object-amended-on-18-december-2026](session-consistency.md#no-session-object-amended-on-18-december-2026).
  A search takes no `MinPosition` and returns no token: the application waits once with
  `WaitForPositionAsync` and the `Position` of its last write, and the search then sees
  that position or a later one.

**Several values and several indexes, the owner, 5 December 2026.** Two capabilities
join this set:

- Equality over a set of values ("in") on the leading part of one index, followed where
  requested by the rest of its key or a range, as one search.
- The intersection of conditions on several named indexes of one entity type, each
  condition an equality, a set of values or a range that this set already allows.

Both are evaluated in the engine before an entity is copied. Reads return owned copies,
so filtering in the application copies every candidate, kept or not; inside the engine
only the entities returned are copied. The caller still names every index; nothing is
selected automatically and nothing scans. Every entity returned matches every condition
in the state it is returned in. The shapes of both ways of access, the order of results,
Limit and Offset, duplicates and nulls are the contract of
[S25Q](../work/epic-1/sprints/s25q.md). A partial index, which holds only the entities
that meet a condition, is not planned (the owner, 5 December 2026).

**Their contract, approved by the owner on 30 December 2026.** It is written out in
[S25Q](../work/epic-1/sprints/s25q.md#the-contract). All of it is built: the search by a set of
values and the key as wide as its index ([how they work](../design/ordered-index.md#a-set-of-values)),
the read by the full key of a unique index ([how it
works](../design/ordered-index.md#the-read-by-the-full-key-of-a-unique-index)) and the conditions on
several indexes ([how they work](../design/ordered-index.md#conditions-on-several-indexes)).

- The results of a search over several indexes come in the order of the index the search is
  called on, and Offset and Limit count in that order.
- An entity is read by the full key of a unique index as by its primary key. Such a read
  says "absent" only when at some moment during it no entity had the value.
- A key may give a value to every field of its index, however many the index has.

**Members of a collection, the beginning of a text and a count, approved by the owner on 1 January 2027.**
The contract is written out in [S43](../work/epic-1/sprints/s43.md#the-contract). All of it is built: [the members of a
collection](../design/ordered-index.md#an-index-over-the-members-of-a-collection), [the beginning of a
text](../design/ordered-index.md#the-beginning-of-a-text) and [the count](../design/ordered-index.md#a-count).

- The path of an index part may go through one List, Set or Map. The entity is then found by each of its members, and
  comes once. The fields of one key are compared within one member.
- An entity without a member is not in such an index. Such an index cannot be unique.
- A key may ask for the texts that begin with a given one, on any index. It is asked for by name, `StartsWith`, and is no pattern.
- The entities that match a key and its conditions can be counted without a copy.

**Cost of a search** over the members of a collection. The search looks through the members of a candidate until one
matches, for its own key and for every condition.

- An entity that was returned, or passed over by Offset, costs one lookup of its key at each further match, and its
  members are not looked at again. So an entity whose thousand members all match costs a thousand lookups and not a
  thousand times a thousand members.
- An entity that a condition rejected is not remembered, since a write may make it match before the search ends. Its
  conditions are asked again at each further match, before its members are looked at, and once only for matches that
  follow each other while the entity does not change.
- A condition with one key, a range or the beginning of a text prepares it once for an entity, however many members the
  entity has. Of a set of values each member finds its own by halving.

The index with the fewest matches therefore still comes first. Of two alike, search the one over the longer collection.

**Cost of a count**, on any index. It looks at every match of its key, as a search to the end does, and copies none. So that
no entity counts twice it remembers the key of each, as that search does, and these keys count against `ReadMemoryLimit`.
Only a count by the full key of a unique index, which is one at most, remembers nothing.

An index on (Section, Name) supports Section equality plus a Name range. It does not
give an efficient Name-only lookup: declare another index or explicitly enumerate
in application code. Do not silently present a whole-index/table scan as a selective
lookup. The direct-index API rejects absent indexes and unsupported key/bound
shapes; it does not fall back to a full scan. Existing explicit .NET enumeration is
separate. The broader deferred OQL scan-fallback policy is unchanged.

Secondary keys are non-unique by default. The subsequent [Unique decision](unique-indexes.md)
adds explicit schema enforcement for complete non-null keys; keys containing null
are exempt. Equality may return zero, one or several roots depending on that definition
and its nulls, with the existing traversal/root/WriteBatch guarantees. No cross-root
join follows from these examples. A highly nonselective index can still produce many matches;
using an index is not a promise of constant latency.

This decision does not add arbitrary executable .NET predicates, expression-tree
translation, computed keys, automatic indexes or a query optimizer.
Those are not prerequisites for this access path. The physical index representation
remains internal; selecting a declared schema index does not expose tree nodes or
native addresses to application code.

**Added by the owner on 14 November 2026:** a declared index may name a field inside an
owned value. A part of the index key is then a path from a field of the entity type
through owned values to the indexed field. A path never goes through a List, a Map or a
Set: indexes over the members of a collection stay outside this milestone. (Amended on 1 January 2027:
the owner brought them into it, [as above](#selected-explicit-declared-index-access).) When an owned
value on the path is absent the component is null and follows the accepted rules for a
null component, including the exemption from a [Unique](unique-indexes.md) index.

## Not selected for this milestone: automatic index selection

The caller supplies structured field conditions; the engine resolves a compatible
declared index. This also needs no textual OQL. It reduces application coupling to
index names and can eventually share planning with a language layer.

However, the facade must define supported condition combinations, selection when
several indexes qualify, composite-prefix rules and what happens when none qualify.
A small deterministic resolver is possible; a general optimizer is not inherently
required. It is still more scope than selecting an index explicitly. Cached plans
could keep steady-state read costs close; no speed difference is claimed without
measurement. Missing-index behavior must remain explicit rather than an accidental
scan in this milestone's indexed path.

## Costs and decision boundary

| Aspect | A: explicit index, accepted | B: resolve from field conditions |
| --- | --- | --- |
| Reads | Direct schema binding and index lookup; result work depends on selectivity | Adds index resolution/validation, potentially cached |
| Writes | Maintain affected indexes before coherent publication | Same index maintenance for the same schema |
| Memory | Existing index keys/locators plus bounded request/result state | Same index memory, with additional condition/plan metadata |
| Startup | Rebuild all declared indexes before Ready | Same reconstruction, plus resolver preparation where used |
| Complexity | Small direct contract, application knows the selected schema index | More flexible field-based facade with selection and failure rules |

Deferring OQL removes language parsing/planning work, not the dominant memory cost
of the required indexes or their write/rebuild cost. No memory or speed multiplier
has been measured for this facade choice.

The selection policy is settled. The signatures, typed/dynamic bindings and result
wrappers are those of the public contract in this repository; the engine implements them.
The calls above are not an implementation plan.
