# Repository Guidelines

`AGENTS.md` is the one instruction file for coding agents and a short statement of how
this project is built. Shared rules live here; `CLAUDE.md` only points to this file.

## Project

Moltaro.Lattice is a schema-driven in-memory object database for .NET: compact storage,
low-allocation access, one master that executes writes, local read replicas, PostgreSQL
persistence.

What exists today is the **public contract** and the **engine** behind it, which is built
in steps: the contract, the samples and the tests run on the engine, and what the engine
does not do yet is refused, never imitated. `README.md` says what works today. The
decision records in `docs/decisions` are the authority for what the database guarantees.
The physical baseline, evidence and planning handoff are in `docs/design`. These describe
intended behavior; a feature is delivered when the README says so.

This repository is public. Nothing specific to a private product goes into it.

## Layout

| Path | Contents |
| --- | --- |
| `src` | The solution, every project and the build settings. Run `dotnet` from here |
| `src/Moltaro.Lattice` | The core library: the public contract except its entry point. No package dependencies |
| `src/Moltaro.Lattice.Engine` | The engine, and `LatticeDatabase`, the entry point that opens a database. Depends on the core library and on no package |
| `src/Moltaro.Lattice.PostgreSql` | PostgreSQL provider using Npgsql. Opens one catalog per dedicated schema |
| `src/Moltaro.Lattice.TestNode` | Isolated database process used by restart tests. Never shipped |
| `src/Moltaro.Lattice.DependencyInjection` | Registration in a container; a thin separate package |
| `src/Moltaro.Lattice.Generators` | The build-time generator of typed protected views, packed as an analyzer |
| `src/Moltaro.Lattice.AspNet.Identity` | Storage for ASP.NET Core Identity; a separate package |
| `src/Moltaro.Lattice.Samples` | Runnable samples of intended use |
| `src/*.Tests` | Tests, one project per library. `Moltaro.Lattice.Engine.Tests` may also test internal mechanisms of the engine |
| `src/Moltaro.Lattice.TestSupport` | Code shared by the test projects; never shipped |
| `src/Moltaro.Lattice.Measurements` | The measurement program: the reference fixture, the scenarios and their manifests. Started by hand; never shipped and not a test project |
| `docs` | Product documentation; `docs/work` holds the epics in progress |
| `docs/design`, `docs/decisions` | Durable engine design reference, accepted decisions, evidence and planning input |
| `src/Prototypes` | Isolated synthetic experiments; not part of the product solution or shipped packages. A prototype may pin its own package versions |

The repository root holds only repository-level files. Code never lives there.

## Keep It Simple

KISS is the base rule for design, code, tests and documentation.

- Start from the simplest thing that fully solves today's case. Prefer one plain rule or
  an existing mechanism over a new one.
- Build what is needed now. What is not needed yet is not built; at most it is noted as
  planned in the document that owns it.
- No speculative abstractions, options, switches, retries, fallbacks or defensive checks
  "just in case".
- When something is awkward to use, fix its cause. Do not wrap it: no adapter or facade
  class around a core type to work around what the core lacks.
- Duplication that is seen and known to recur is removed when it is seen: the shared
  place is made then, not when a third copy appears. That is not a speculative
  abstraction; it removes what already exists.

Simple is not the goal by itself. Do not make something simpler by dropping a guarantee,
blurring a boundary or pushing the difficulty onto the caller. The target is the simplest
design that keeps every accepted guarantee. When simple and correct disagree, correct
wins. When simple and fast disagree, measure before choosing.

Simplicity and readability are what keeps this system possible to maintain and to extend,
and they are guarded as correctness is. The system is complex and its performance targets
are high; that is the reason to keep every part as plain as its guarantees and its
measured figures allow, never a licence for clever code. Where a simpler or more readable
form keeps the same guarantee and the same figure, it is the form to write. Code that is
not in that form is technical debt.

- Technical debt is looked for, not waited for. Once per stage of an epic, when its last
  sprint is merged, a separate agent in the role of the architect steps back over what
  has been built, not only over the last change, and names what should be refactored; the
  [development process](docs/work/process.md#the-architects-review) says how.
- What it names becomes a task with a place in the plan, or is refused with a written
  reason. It does not stay a remark.
- Refactoring is part of the work and has a place of its own in the plan: a refactoring
  sprint between two sprints, so that a change of structure is never mixed with a change
  of behavior. It changes no behavior and no assertion of a test; the tests are what
  makes it safe.

## Architectural Principles

These hold across the contract and the engine.

1. **The schema is the authority.** Entity types, fields, keys, indexes and the optional
   .NET class of an entity type are declared in the schema. It is compiled once and can be
   saved and loaded. Nothing is discovered by searching types at call time: a class is
   matched to its entity type once, and calls afterwards use what that produced.
2. **Two equal ways to the same data.** Every data operation exists for entity classes
   and for records addressed by name, member for member, with the same rules. A .NET class
   is optional; access by name is not a second-class path.
3. **Reads return owned copies.** Nothing the caller holds changes when the database
   changes, and editing a copy changes nothing until it is written. A read is coherent for
   one entity; several reads are not a snapshot.
4. **One master executes writes; children follow.** Application code uses a master and a
   child through the same interface and does not branch on the role. In the planned mode in which
   the application's own tables hold the data, the application writes them on any node, and
   the one master distributes what was committed.
5. **Atomicity is explicit.** One write is atomic for one entity. Several writes are
   atomic only when they are submitted together as one write batch, which may address
   several entity types and stays inside one database. Separate calls are
   never atomic together, there is no transaction that spans application code, and
   nothing spans two databases or an external one.
6. **Three identities stay separate.** A revision identifies one state of one entity, a
   position says how far the database history has been applied, an operation id identifies
   a submitted write. None stands in for another. A change mark of the planned mode names a
   transaction of the application's own database and is none of the three.
7. **Never a stale or approximate success.** An operation that depends on a position waits
   for it or fails. An index search uses the named index or fails; it does not read
   everything instead. A requested mode is honored or refused, never quietly replaced.
8. **Explicit over implicit.** The caller names the index, selects MemoryOnly, waits for the
   position it depends on. Defaults are the safe choice. An expected outcome, such as an
   absent key, is a result; a failed condition is an error with a code.
9. **Waiting is finite and outside locks.** No lock is held across I/O or an `await`.
   Every wait has a timeout and honors cancellation. A timeout or a limit that an
   application can observe is an option with a default, validated when the instance
   opens; it is never a constant in the code. A limit exists only where the engine cannot
   work without it or a resource cannot hold the work. The database does not cap what an
   application chooses to do: no default turns ordinary load into a refusal, and where it
   can the database waits or slows down instead of refusing. This speaks of a running instance. What a
   schema may declare is a rule of the schema language: it is fixed, stated in the
   contract and the same in every process, because a schema has to mean the same on every
   node. A type that takes more than one lock documents the order.
10. **One instance, one database.** Instances are independent; an application may have
    several. No static mutable state, except where a comment says why.
11. **Dependencies point one way.** The contract and the engine make the database, and a
    storage provider makes it durable. `Moltaro.Lattice`, the public contract, depends on
    nothing outside .NET; the planned public storage provider contract belongs there.
    `Moltaro.Lattice.Engine` depends on the contract and on no package: its structures are
    its own. A storage provider is an assembly of its own that depends on the contract,
    not on the engine, and owns its database driver. PostgreSQL is planned for
    the first release and SQL Server for later. No other shipped
    assembly references a database driver. The engine owns what makes the stored state
    correct; a provider only stores it ([Q09.6](docs/decisions/persistence-backends.md)).
    Inside an assembly a folder is a namespace and one responsibility, and folders depend
    on each other in one direction. A folder that holds several layers of one
    responsibility has a sub-folder for each: the sub-folders are parts of that
    responsibility, the direction holds between the folders of one level, and the type
    that is the entry point of a folder may call into its sub-folders. Public types stay
    in the namespace the contract gives them. An integration is its own thin assembly,
    named for what it is for.
12. **Performance is a design goal, proven by measurement.** Avoid needless copies and
    allocations on read paths, but justify added complexity with a number.
13. **Safe defaults for ordinary use.** Once the caller has made the required
    choices, the database protects itself without tuning. Every optional setting
    must solve a concrete application problem. A caller who leaves it out should
    never need to understand the engine to operate safely. Apply this to storage
    providers and integrations as well.

## Quality Priorities

When two good things pull apart, the zone of the code decides which one wins. Read each
row left to right: an earlier quality is not traded for a later one.

| Zone | Priorities, in order |
| --- | --- |
| Engine: storage, indexes, the read path, applying replication | Correctness → speed → memory → readability → flexibility |
| Public contract | Correctness → clarity of use → stability → speed |
| Integrations, samples, tests | Readability → simplicity; speed does not matter |

- **Correctness is first everywhere.** For a database it means: nothing lost, nothing
  applied twice, nothing stale returned as current.
- **Speed of access comes first after correctness.** The database is for hot data that a
  few threads change now and then and that is read very often, on every node: reads are
  fast and never blocked, on every node, and a child starts fast. Data stays outside the
  managed heap because the pauses of the garbage collector stop all work.
- **Memory is a guarded cost, not the goal.** It is valued, because more data can be
  held: every gate reports it, it does not grow without an explained cause, and plain
  waste is removed where that costs no speed. Read speed is not traded for it.
- **Reads win over writes.** Where a design trades the cost of a read against the cost of
  a write, the read wins while writes meet their targets, and the cost to a write is
  reported with its figure.
- **A performance claim needs a measurement.** "Faster" or "fewer allocations" is accepted
  with a number from a benchmark or an allocation test, not by argument. Without one, the
  simpler code stays.
- The contract must not make the engine slow: a signature that forces boxing, copying or
  an allocation per call on a read path is a defect of the contract.
- **Readability is fourth in the engine, not optional.** It gives way only to a guarantee
  or to a measured figure, and then a comment at that place says which. Without one of
  the two, the readable form stays.

## Design Patterns

Patterns are vocabulary for explaining a decision, not a requirement to meet. No pattern
is applied because it exists.

- Put logic where the data it needs lives.
- Introduce an interface only at a real boundary: the public contract, a storage provider,
  a replication transport. One implementation behind a private interface is not a boundary.
- In the engine's hot paths, design from the data: plain structures, spans, no virtual
  dispatch and no allocation per entity. Object-oriented patterns that cost a call or an
  object per item do not belong there.
- Elsewhere a known pattern is welcome when it removes real duplication or names a real
  variation. Say which problem it solves; if that cannot be said in a sentence, leave it out.

## The Contract Comes First

A feature starts as contract: public types with documentation, a sample of its use, and
tests that state its behavior. Implementation follows, possibly much later and elsewhere.

- Respect the stage that was agreed. "In the facade, not implemented yet" means exactly
  that: the entry points throw `NotSupportedException`, the tests that need the feature
  are skipped with a shared reason, the sample is written and reports where it stops. Do
  not add stand-in logic to the engine unless asked.
- Checks that need no engine belong to the contract and work from the start: resolving a
  declared name, validating an argument against the schema.
- When the implementation arrives it has to pass the tests that were written for the
  contract. Do not weaken or delete a test to get a green run.
- Nothing has been released. There are no compatibility shims: when something is replaced,
  remove the old code, tests and documentation in the same change.

## Code Style

Language and build:

- C# on .NET 10, nullable enabled, warnings are errors. `dotnet format --verify-no-changes`
  stays clean.
- Package versions are managed centrally in `src/Directory.Packages.props`; a
  `PackageReference` has no `Version`.

Organization:

- One type per file, named after the type. The generic form of a type that also has a
  non-generic one goes to `Name.Generic.cs`.
- A folder is a namespace and one responsibility. No `Internal`, `Helpers`, `Utils` or
  other folders that collect unrelated types.
- `internal` by default. A type is public only when it is part of the contract.

Naming:

- Public types start with `Lattice`; interfaces with `ILattice`. Small values written
  inside every call, such as `IndexKey` and `IndexBound`, stay short.
- Every enum type ends with `Enum`.
- Asynchronous methods end with `Async` and take a `CancellationToken` last.
- Private fields are `_camelCase`.
- Name things for what they do for the user, not for the framework mechanism inside.
- Words: a stored object is an *entity*; a replica is a *child*; the per-type access
  object is a *set*. Any number of threads may write, and writes are prepared and
  published one at a time: the thread that does it is *the publishing thread*, and
  Lattice is never said to have a single writer.

Shape of the public API:

- Something that answers at once from local memory is synchronous. Something that can
  wait is asynchronous. A read is therefore synchronous: a caller that depends on a write
  waits for its position once with `WaitForPositionAsync`, then reads.
- `LatticeException` with a `LatticeErrorEnum` code reports what the database decided.
  `ArgumentException` and its relatives report a caller's mistake.
  `ObjectDisposedException` follows a close. `NotSupportedException` marks what is not
  implemented.
- An asynchronous member throws at the call only what the caller can know from its own
  arguments. Everything that depends on the state of the database, a close included,
  comes through the returned task.
- Use ordinary results for expected outcomes; reserve exceptions for failures.
- Every public member has XML documentation: what it does, what it guarantees, what it
  does not, and which errors it reports. Plain sentences, no restating of the signature.

Writing code:

- Write for a reader. Descriptive names, one statement per line, blank lines between
  steps; no nested ternaries or dense chains.
- Keep a method focused, without splitting a simple operation across needless helpers.
- A comment is in English and short: one to three lines, rarely more. Write one only where
  the code cannot say it: an invariant, an ordering requirement, what a lock protects, who
  owns memory, a non-obvious reason. Do not restate a contract that a test, an XML doc or
  a decision record already states; name that place instead. A measured figure that
  justifies a constant stays beside the constant, as the number and what it measured.
- No comment on a member whose name already says what it does. No legal-style
  enumerations of every case.
- A comment has to be readable by someone who was not here when the code was written. It
  states the rule and its reason in its own words. It refers only to what lasts: a
  decision record or a design document by its file, an entry of the exceptions register
  by its number, a third-party source with its licence and commit. It does not cite a
  sprint, a review round, a date, a role or a working document — "the brief of S09",
  "review round 1", "the planner's point 4": that history belongs to the commit message,
  and the working documents of an epic are removed when it is finished.
- What is not built yet is said once, where it is refused, without a sprint number.
- The head of a type is at most five lines: what it is for and what protects its state,
  with a pointer to the design document. Narrative belongs in the design document, not in
  the code; reasoning that exists nowhere else moves there in the same change.
- Existing long comments are not rewritten for their own sake; a change that touches the
  code shortens the comment it touches.
- A prefix that states the context of a method is welcome and kept: "Under the lock:",
  "After the lock:", "For a child:".
- Distinguish "not loaded", "confirmed empty" and "failed". Never return an invented empty
  result in place of a failure.
- No reflection on a call path. No duplicated checks. No redundant models.

## Tests And Samples

- A public behavior has a scenario test that reads like its use. A test name is a
  sentence stating the behavior.
- Tests use the public API, with two exceptions. The internal switch that holds back a
  child's replication, so that waiting can be tested deterministically. And the
  engine tests — `Moltaro.Lattice.Engine.Tests` and the planned projects
  `Moltaro.Lattice.PostgreSql.Tests` and `Moltaro.Lattice.Cluster.Tests` — which test
  mechanisms that have no public surface: layout, allocation, ownership, what the provider
  stores, failures injected into the engine or into a connection. Each such test states
  an invariant written in a decision record or in the engine contract, never how the code
  happens to be built. Two programs that are never shipped, the planned node program of the
  cluster tests and the measurement program, have the same access under the same
  condition. The tests of the engine also address the reference fixture inside the
  measurement program, to state that it does not change, and the harness of the memory
  gate there, to state that it is correct; they never assert a size or a time it reports.
- Code that two or more test projects need lives once, in `Moltaro.Lattice.TestSupport`,
  and is not copied between them. That project is never shipped and contains no tests of
  its own: a shared suite in it, such as the tests of a storage provider, runs in the
  test project of each provider. What only one test project uses stays in that project.
- A test project is organized like a library: a folder is a namespace and one area of
  behavior, and the tests of an area sit together with the schemas and helpers that only
  they use. The root of a test project holds what the whole project shares, never a list
  of every test class.
- A child may lag. A test waits for a position; it does not assume, and it does not
  sleep where a deterministic way exists.
- A feature that is not implemented has its tests written and marked
  `[Fact(Skip = ...)]` with one shared reason. Skipping is never used for a flaky test.
- Tests come first. On the full track of the
  [development process](docs/work/process.md), the agent that implements a sprint writes
  its tests from the brief and commits them before any of its implementation. After those
  commits it does not change what they assert: a test that looks wrong is reported, not
  edited. The independent view comes from others: a reviewer holds the tests against the
  acceptance of the brief, sentence by sentence, and on a sprint that changes a guarantee
  of the engine a second agent, the breaker, writes probe tests of its own against the
  guarantees the sprint states.
- The samples project shows intended use and runs to the end with `dotnet run`. A sample
  of an unimplemented feature is still written; the program reports where it stopped.
- Code shown in `README.md` must compile against the current contract.

From `src`:

```bash
dotnet build
dotnet test
dotnet format --verify-no-changes
dotnet run --project Moltaro.Lattice.Samples
```

## Documentation

- Write user guides for the person building an application. Start with a familiar
  situation, show what the database does by default and tell the reader what
  to do if it fails. Use a small example to explain a tradeoff. Introduce a
  technical term only when the reader needs it and explain it on first use.
  Keep optional tuning out of the first run. In the reference, state when to
  change a setting, what it costs and what happens if it is omitted.
- Documents are written plainly and briefly. A sprint record fits about one screen.
  Detail and raw output stay outside Git.
- Everything in the repository is written in English: documentation, code comments, XML
  documentation, test names and commit messages. This holds whatever language the task
  was given in.
- A document lives next to the code it changes. Product documentation is in `docs`;
  working documents, the epics, are in `docs/work`. The plan for using this database
  inside another product belongs to that product's repository.
- A decision is not an implementation. Say plainly what exists and what is planned.
- When behavior changes, update the document that owns it in the same change.
- The architecture documents describe what is there. When a larger block of work is
  finished — a sprint, an epic, a change of the public contract — compare `README.md`,
  `docs/design/architecture.md` and the documents they point to with what now exists.
  Correct every statement of status, every name, limit and described behavior that no
  longer holds, in the same change, and rebuild `docs/design/index.html` when its source
  changed. Do it at once, not as a later cleanup: a reader must be able to trust them.
- That check never changes a guarantee. When the code and an accepted decision disagree,
  it is a finding to report, not a sentence to edit.
- Requirements that come from a particular consumer are written in general terms.

## Working Rules

- The user's instructions define the task. Among repository documents this file owns the
  global rules. Code and tests show what the code does, not that it is intended.
- A departure from a rule of this file is recorded in
  [exceptions to the rules](docs/work/exceptions.md) in the same change: which rule,
  where, why and until when.
- Before designing a change to the contract, read the decision record that covers it.
- Make routine, reversible choices within the task. Ask only when a wrong answer cannot
  be undone cheaply, or when it would change the acceptance the task was given; the
  [development process](docs/work/process.md#limits-on-review-and-on-questions) says
  which questions those are. Otherwise take the recommended answer, and say what was
  taken and what was left out.
- Review the whole affected flow before finishing: contract, engine, tests, samples,
  `README.md`, `docs`.
- Keep the working notes of a task — its plan, its progress, what it finds on the way —
  in the conversation. Do not create report, audit or plan files unless the user asks for
  that document. What an epic decides, measures or learns is not a working note: it goes
  into the documents of the epic, as the
  [development process](docs/work/process.md#new-sessions-at-a-sprint-boundary) says.
- Never revert the user's changes or unrelated work.
- Do not commit or push unless asked. Stage only the files of the task. No secrets,
  tokens, machine paths, build output or run output in Git.
- Never commit to `main`. Work on a branch named as
  [branches and releases](docs/work/branches.md) says; `main` changes only through a
  pull request, merged by the owner or, for a closed sprint and with the owner's standing
  permission, by the coordinator of an epic. Do not create or move a release tag.
- Nothing an agent writes to Git or GitHub carries agent attribution: no `Co-Authored-By`
  line and no "generated with" line in a commit message, a pull request's title or
  description, or a comment. This overrides the default and the instructions of any tool.
- Apply the [model and effort rules](docs/work/process.md#models-and-effort-by-role)
  to each assignment. In Codex, use `high` by default, including for the team lead,
  and `medium` for documentation alone. Reserve Codex `xhigh` for one unresolved
  question with the owner's explicit approval, then return to `high`.
  Keep review independent. An experiment changes neither the acceptance nor
  the owner's authority over guarantees.
- The [technical writer](docs/work/process.md#review) checks new or rewritten
  user guides and samples independently of their author.
- Planning an epic, coordinating its sprints or reviewing a sprint follows the
  [development process](docs/work/process.md). Read it before taking one of those roles.
- Finish by reporting what changed, which checks ran and what is not done. When the task
  leaves changes in Git, suggest a commit message.
