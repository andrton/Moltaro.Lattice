# Epic 3. After the first milestone

**Status:** not started; comes after [Epic 1](../epic-1/README.md). Opened on 18 November 2026 by the owner's
decision, to hold what belongs to neither Epic 1 nor [Epic 2](../../design/identity-stores.md). On 1 January 2027
it took over the sprints of Epic 1 that serve only data Lattice itself stores
([why](../epic-1/decisions.md#the-new-order-of-1-january-2027)). They have their briefs. The requirements R1, R2
and R4 are not designed yet; each gets its decision record before it gets a sprint.

## Goal

Two things. **Data that Lattice itself stores can be run for years:** it is restored from a backup, moved to a
new schema, watched, and measured under load. **And what an application needs beyond the first milestone:** to
learn of changes without polling, to find what refers to an entity, and to ask questions
the explicit index search does not answer.

## Scope

**Included.** The sprints taken over from Epic 1, [below](#sprints). As requirements: a subscription to changes;
the lookup of the entities that refer to a given entity.

**Candidates, taken from "Outside this milestone" of Epic 1; each needs the owner's
decision before it becomes a requirement here.** A query language with its parser and
planner; joins; automatic choice of an index; snapshots across calls; lazy conversion of
mixed schemas; generic continuation by the last key; maintenance commands.

**Not here.** A partition layer and the election or promotion of a master, which are not
part of the design; taking part in a transaction of the application (Q09.3 stands: with the
[application's own tables](../../design/questions/application-tables.md) it is not needed).

## Requirements

| # | Level | What is needed | What needs it | Today |
| --- | --- | --- | --- | --- |
| R1 | Must | An application subscribes, on a child as on a master, to the changes of the database and is told of each committed change after the node has applied it — which entity type, which key, whether it was written or deleted, at which position — without polling. | A service that reads from a child and must react to changes made elsewhere | Not in the contract. The node already applies changes in order, each transaction at one position (Epic 1, S11) |
| R2 | Must | Given an entity, an application gets the entities that refer to it, quickly and without reading everything: through every reference field of the schema whose target is that entity's type. | Finding what depends on a changed entity, for example to notify it | Partly planned: a reference stores the key of its target (S18) and a declared index on a reference field finds the entities holding a given key (S14, S18). Not planned: a reference inside a collection, and one call across all referring types and fields |
| R3 | — | Moved to Epic 1 on 1 January 2027: an index over the members of a collection is [S43](../epic-1/sprints/s43.md). | R2, when references are kept in a collection | Planned |
| R4 | Open | Observability. An instance publishes its state and its work through the instruments .NET itself provides — `System.Diagnostics.Metrics` for measurements and `System.Diagnostics.ActivitySource` for traces — so that an application exports them with the collector it already uses (OpenTelemetry, and through it Prometheus, Grafana and hosted services) and the database depends on no package for it. What is published is decided when the epic is designed; the first candidates are what the engine already counts: memory in use against the limit, retired memory, bytes waiting for delivery to a child, the applied position of a child against the master's, writes refused by reason, the state of an instance. Instruments are named per instance, so several databases in one process stay apart. | An application that watches its database with the collector it already runs; asked by the owner on 19 November 2026, as the planner relays, its priority his to set | Nothing: the engine keeps counters that only tests and the measurement program read |

## Open questions

1. R1: does a notice carry only the identity of the change or the entity as well; what a
   subscriber that is slower than the changes gets (the database does not hold a lock or
   unbounded memory for it — principle 9); what it gets when a child has reloaded and
   cannot say what changed (a notice "everything may have changed" is the honest answer);
   whether a subscription can start from a position; whether it filters by entity type.
2. R2: one call for all referring types and fields, or the application names each index;
   whether the declaration of a reference field asks for the lookup or every reference
   field has it.
3. Which candidates of the scope become requirements, and in which order.

## Sprints

In this order, each after the one above it, unless the owner sets another order when the epic is planned. The
requirements above get sprints then too. The briefs were written for Epic 1; the planner goes through them
before the epic starts, as the [development process](../process.md#the-plan) asks before every stage.

| Sprint | Result | Needed when |
| --- | --- | --- |
| [S34C](sprints/s34c.md) | A write batch checks an entity it does not change | Two entities must agree and no foreign key of PostgreSQL stands behind them |
| [S36](sprints/s36.md) | Restore and a new history | Data that Lattice stores comes back from a backup |
| [S37](sprints/s37.md) | Schema migration by an offline tool | Data that Lattice stores gets a new schema |
| [S39](sprints/s39.md) | Diagnostics | An operator watches the nodes from outside |
| [S40](sprints/s40.md) | Ordinary-load gates | The promised speed is proven for a durable master with 5 and 10 children |
| [S41](sprints/s41.md) | Burst and recovery profile | The same for a burst of writes |

The requirements they close are [R31 to R36 of Epic 1](../epic-1/requirements.md), and the release checks and gates are
in its [acceptance](../epic-1/acceptance.md). Both move here when Epic 1 closes and its documents are removed.
