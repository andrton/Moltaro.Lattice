# Current work

The work is organized in epics. An epic is a result that is useful on its own; it is
delivered over several sprints.

| Epic | Result | Status |
| --- | --- | --- |
| [1. Core](epic-1/README.md) | The database engine behind the public contract, as the first production milestone. Since 1 January 2027 it finishes with the use that has a user waiting: an application keeps its own PostgreSQL tables in memory on every node | In progress. Planned on 14 November 2026 from the accepted [engine design](../design/planning-handoff.md) and approved by the owner; [reordered](epic-1/decisions.md#the-new-order-of-1-january-2027) on 1 January 2027. The epic document has the status of every sprint |
| 2. Storage for ASP.NET Core Identity | A package that keeps the users and roles of a standard ASP.NET Core Identity application in a Lattice database | Done on 22 December 2026, in three sprints and a refactoring sprint: the stores work on a master, through a child and after a restart, passkeys included. What it delivered is in the [Identity guide](../guide/identity.md) and the [design of the stores](../design/identity-stores.md) |
| [3. After the first milestone](epic-3/README.md) | Restore, schema migration, diagnostics and load gates for data that Lattice stores; change subscription and the lookup of referring entities | Not started. Opened 18 November 2026; took over six sprints of Epic 1 on 1 January 2027. Comes after Epic 1 |

The [refactoring backlog](refactoring.md) holds what the architect's review and the
reviews of understandability have named, and the P3 findings a review left after its last
round, until a refactoring sprint carries it out; what is done or refused moves to the
[refactoring archive](refactoring-archive.md).

Epic 2 ran beside Epic 1, in branches of its own. It was the first
real consumer of the database and adapted to it: the scope of the engine is set by its accepted
design, not by a consumer.

How an epic is planned, carried out sprint by sprint and reviewed is described in the
[development process](process.md). Where the commits go, what `main` refuses and how a
version is released is in [branches and releases](branches.md). Every place where the
project departs from a rule of `AGENTS.md` is recorded, with its reason, in
[exceptions to the rules](exceptions.md). A question that a sprint finds and that nothing
answers yet is written down in the [open questions](open-questions.md); the owner reads
those a sprint added when it closes, and they are gone through with him when an epic
closes. An answered question moves to the [answered questions](open-questions-answered.md).

## How an epic document is written

An epic starts as one file, `epic-<number>-<short-name>.md`, with these parts:

1. **Goal** — the result and who it is for.
2. **Scope** — what is included and what is deliberately left out.
3. **Requirements** — numbered `R1`, `R2`, …; each says what is needed, what needs it and
   whether it exists today. Other documents refer to them as "Epic 2 R3".
4. **Acceptance** — how we know the epic is done.
5. **Open questions** — decisions that are not made yet, each with the options.
6. **Sprints** — the order of work, without dates. An epic that is ready to be carried out
   has one brief per sprint, as the [development process](process.md#the-plan) describes,
   and the status of each sprint. Before that, an outline of stages is enough.

An epic whose sprints have briefs is a folder, so that an agent reads the index and the
brief of its sprint instead of the whole epic. Epic 1 is the folder
[`epic-1/`](epic-1/README.md): an index with the goal, the scope, the rules of its sprints
and the status of each, one file for each other part, and one file per sprint under
`sprints/`. Epic 2 was such a folder until it was finished, and Epic 3 is the folder
[`epic-3/`](epic-3/README.md).

A requirement level is one of:

- **Must** — the epic cannot be finished without it.
- **Should** — needed for a good result; a documented workaround is acceptable at first.
- **Release** — not needed to develop and test, but needed before anybody relies on it.

When an epic is finished, what it delivered is described in the product documentation, and
its working document is removed from this folder.
