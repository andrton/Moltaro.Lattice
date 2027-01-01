# Open questions

Questions that came up while a sprint was carried out and that no brief, decision record
or rule answers. Each is written down when it is found, so that it is not settled by
whoever happens to write the code, and not forgotten.

A question that blocks a sprint does not wait here: the coordinator stops and asks the
owner, as the [development process](process.md#when-to-stop-and-ask-the-owner) says. This
register is for what does not block: the sprint goes on, and the entry says what was done
in the meantime.

## How it is used

- **Who writes.** The coordinator, when an agent or a reviewer reports a gap, or when it
  finds one itself. An agent reports; it does not decide.
- **What an entry says.** Where the question was found, the question itself, what the
  code or the tests do until it is answered, and who has to answer it. An entry may be
  *taken*: the coordinator took the recommended answer and the work went on, as the
  [limits on questions](process.md#limits-on-review-and-on-questions) say. A taken
  answer counts as answered for an entry that names a sprint as its limit.
- **When it is looked at.** When a sprint closes, the coordinator names the entries the
  sprint added in its report to the owner. When the coordinator prepares a sprint, it
  reads the open entries that name that sprint and does not start it before each of them
  is answered or moved to a later sprint by whoever decides it. Before the contracts of a
  stage are written, the planner goes through the open entries and takes up those the
  stage touches. When an epic closes, every entry is gone through with the owner: none
  stays open without a decision to carry it into the next epic.
- **How it ends.** An answer comes from whoever the entry names as deciding. A rule of
  the public contract that no standing rule gives is the owner's; what follows from a
  rule that already stands the planner answers and reports to the owner. It is entered
  here with its date and with who gave it, and the
  rule it gives goes where it belongs: a decision record, the epic document, a brief,
  `AGENTS.md`. The entry then moves, unchanged, to the
  [answered questions](open-questions-answered.md) and says where the rule now lives.

## Open

### Q35. What the root layout of S05 leaves to later sprints

| | |
| --- | --- |
| **Found** | 15 November 2026, contract of Epic 1, sprint S05 |
| **Question** | Seven points of entries Q34 and of the reviews of S05 and S06 reach into later sprints and need the planner's word there. (1) S06: `RootLayout.Compile` refuses an entity type with a field it cannot store yet, and the engine contract wants an oversized fixed part reported before data is admitted, while the brief of S06 refuses at a write; when does the engine compile a layout, and when does an application see `InvalidSchema`? (2) S08 and S09: is the size of an entity, as an application's limit counts it, the fixed part plus the encoded bytes of its String and Binary values, and is `PreparedWrite.EncodedSize` the same number? (3) S10: a value in a root is stored in the byte order of the machine; which order have the blocks a child receives? (4) S20: an inline descriptor holds an offset and a length and no capacity; where does the capacity that a partial update needs live? (5) S37: every layout has `LayoutVersion` 1; how is a changed layout numbered? A root of another entity type passes the check of a reader as long as every layout has version 1. (6) S09: one String or Binary value holds at most 4,094 chunks of 65,504 bytes, 268,173,376 bytes, the bound of one directory block; when `MaxEntitySize` becomes an option, a larger setting still gets `WriteRejected` for such a value. Is that bound stated with the option, or is the directory to grow? (7) S18 and S19: one String or Binary value is bounded at 268,173,376 bytes of its stored encoding, and the documentation states the bound at the field type; does it hold for each element of a List, each key and value of a Map, each member of a Set and each field of an owned value? |
| **Until answered** | The readings of Q34 stand for S05. Point 1 is answered by the planner, 15 November 2026, and written into the brief of S06: the engine compiles the layout of every entity type when the database opens; a fixed part larger than one block fails the open with `InvalidSchema`; an entity type the engine cannot store yet gets no layout and does not fail the open. Points 2 and 6 are answered with the owner's decision O19 of 15 November 2026 and by the planner: an application has no limit on the size of an entity any more, and `PreparedWrite.EncodedSize` keeps its meaning for the accounting of queued input, worded with the contracts of S08 and S09; one String or Binary value holds at most 268,173,376 bytes as a fixed rule of the storage format, the directory does not grow in this milestone, and a value above it is `ValidationFailed` with the field named. Point 3 is answered by the planner, 15 November 2026, in the brief of S10: blocks travel in the byte order of the sending machine, the Hello carries the byte order, and a peer of another byte order is refused; no conversion is built. Point 7 is answered by the planner, 23 November 2026, in the brief of S18: the bound is the same number at every position, for each element, key, value, member and field of an owned value, S18 checking it for a field of an owned value and an element of a List and S19 for a key, a value and a member of a Map and a Set; a value above it is refused as the write is refused today, the refusal naming the place of the value as the validation of a write names a place today |
| **Answer to point 4** | The planner, 24 November 2026, with the internal contract of S20. The end of a fresh holder bounds inline capacity. New and retained bytes are placed again with offsets relative to that holder. When the inline area cannot hold a value, the existing out-of-line rule applies. An inline descriptor carries location and length. A published holder's payload is immutable. |
| **Decides** | The planner: point 5 before the contract of its stage |
| **What the code does** | Since S19 the engine compiles every entity layout at open. A root with a Map fits at 65,536 fixed bytes. At 65,537 bytes the open fails with `InvalidSchema`, names the entity type and leaves the instance Closed. The value bound in point 7 applies to Map keys and values and Set members in every permitted position. |

### Q40. What decision O18 asks of the stages whose contracts are not written yet

| | |
| --- | --- |
| **Found** | 15 November 2026, the owner's decision O18 on the limits of a write batch |
| **Question** | A batch has no limit of its own, and a bounded buffer never refuses one transaction for its own size. The briefs of S09 and S17 say what follows for the queued write input and for the batch. Three places wait for the contracts of their stages: the journal and the application of the base, where one transaction larger than a batch of base application is applied alone, within bounded memory; replication, where one transaction larger than the pending replication buffer is delivered, and a child that cannot hold it pauses as Q14 says and reloads by S34; and the hard limit of the journal as the one storage bound a batch can meet. |
| **Until answered** | The engine contract states the rule under its table of settings; nothing before S09 depends on it |
| **Decides** | The planner, with the contracts of the stages of S26 to S29 and of S33 to S36 |

### Q52. Does the write path need the parallel form?

| | |
| --- | --- |
| **Found** | 17 November 2026, the study of Epic 1, sprint S09, part 2 |
| **Question** | Writes are prepared one at a time under the lock of the writes, so several calling threads write less in total than one, and one write of a large entity holds the lock while it is encoded. The form that scales writers in established systems fixes the order first and lets each caller encode in parallel, which needs an arena that allocates on several threads. Does the write path need it? |
| **Until answered** | Writes are prepared one at a time under the lock of the writes. The owner chose on 17 November 2026, through the planner's session, not to build the parallel form now |
| **Disposition, 14 December 2026** | Keep serial preparation. The owner accepted the current architecture and [S28 results](epic-1/sprints/s28.md#restart-results) as the handoff point. Propose parallel preparation to the owner only if a representative workload misses its target and traces attribute the shortfall to preparation. The milestone targets still apply. |
| **Earlier evidence** | S09, part 2, measured on 17 November 2026. one write of 32 MiB holds the lock of the writes 2.6 to 2.7 ms (p99 5 to 7 ms); small writes of another caller beside a caller that writes such entities one after another fall to 1,500 to 4,300 a second with waits of up to 112 ms, against 0.57 to 0.91 million a second on S08 and 1.24 to 1.44 million on S09, which encoded outside its lock. The ordinary profile has no such entities. The figures and what was tried are in the [document of Epic 1](epic-1/README.md), "Measured results" |

### Q71. Should a write refused at a full budget wait for compaction after deletes?

| | |
| --- | --- |
| **Found** | 4 December 2026, the study of the reserve for one delete (Q70), Epic 1, sprint S25 |
| **Question** | A delete frees slots inside segments, not bytes of the budget; the budget gets bytes back only when maintenance empties a segment beyond the one it keeps ([automatic incremental compaction](../decisions/allocation-and-compaction.md#automatic-incremental-compaction)). So at a full budget an insert can still be refused right after deletes have made a segment emptiable. Q14 as amended waits only for the reads that hold retired memory, and O20 asks the database to wait where it can instead of refusing. Should a write refused at a full budget wait, bounded, for compaction when deletes have made a segment emptiable? |
| **Until answered** | Such a write is refused after the resolution of Q14, as today; nothing changes in S25 |
| **Decides** | The planner, and the owner if it changes a guarantee, with the figure of the first step of [S41](epic-1/sprints/s41.md): at a full budget on the fixture, delete a given share of the entities spread across segments, and record the time until the first insert is admitted |

### Q76. Should an entity type have variants?

| | |
| --- | --- |
| **Found** | 5 December 2026, the owner's trial of Lattice on a real dataset of an application |
| **Question** | One type of that data comes in one of several variants, each with fields of its own beside the common ones, as a .NET class hierarchy holds them. The schema has no polymorphic or union type, so the trial typed the common fields and kept the part of each variant as Binary. Should an entity type, or an owned type, declare variants, each with its fields, so that a read returns the right variant and an index can address their fields? |
| **Until answered** | An application types the common fields and keeps the rest as Binary or as an owned value per variant, each nullable. |
| **Decides** | The owner. He asked on 5 December 2026 for it to be discussed, not planned yet. |

### Q77. Should an index hold a value computed from other fields?

| | |
| --- | --- |
| **Found** | 5 December 2026, the owner's trial of Lattice on a real dataset of an application |
| **Question** | That application indexes values computed from other fields, such as a status that is the first of three set fields, computed by a function of the object. A Lattice schema is the same on every node and is saved, so it cannot hold a .NET function. An index of computed values would need a language of expressions in the schema. Is that wanted, or does the application store the computed value as a field it keeps in step? |
| **Until answered** | The application stores the value as an ordinary field and keeps it in step when it writes. |
| **Decides** | The owner. The planner recommended on 5 December 2026 to leave it until a language of queries is planned. |

### Q78. Fields that are usually null still take their whole width

| | |
| --- | --- |
| **Found** | 5 December 2026, the owner's trial of Lattice on a real dataset of an application |
| **Question** | Lattice took several times the size of the data in its serialized form. The largest part was a list element of 28 fields, many of them usually null: 376 bytes each in Lattice against 127 bytes serialized. The root layout reserves every fixed field at its width and 16 bytes for every String, Binary and collection, null or not ([milestone 1 engine contract](../design/milestone-1-engine-contract.md), the root layout). Every Dictionary text keeps a descriptor of 16 bytes. A small Map in each element cost about 55 bytes. Should the layout give less to absent fields, and at what cost to a read? |
| **Until answered** | The layout stays as it is; G1 reports its bytes by component. |
| **Decides** | The planner, with a study of established layouts (such as a bitmap of present fields, or a table of offsets per record) and a measurement of the read, when stage 6 is planned. A change that costs read speed goes to the owner. |

### Q79. Loading large nested entities is slow

| | |
| --- | --- |
| **Found** | 5 December 2026, the owner's trial of Lattice on a real dataset of an application, a partial measurement of load speed |
| **Question** | One thread loaded 440,646 entities through the access by name, in write batches of 2,000, into a MemoryOnly master with 15 indexes. Most of the entities hold a list of about ten elements of 28 fields, with several Dictionary texts and a small Map in each element. Storing them took about 62 µs an entity, 27.3 s in all; the mapping of the application's objects to `LatticeRecord` is inside that figure and was not timed apart. Reading the serialized data into the application's objects took about 7 s, so storing was about three quarters of the load. The write lanes of the engine measure small entities. What does a write of a large nested entity cost, part by part: the record's mapping, the copy of values, collections and texts into the arena, the indexes? Which part is waste? The runs shared a loaded workstation, three runs each. |
| **Until answered** | Nothing changes. The figure is a hint, not a measurement of the engine. |
| **Decides** | Start in [S27](epic-1/sprints/s27.md) with a PostgreSQL transfer and open baseline. [S28](epic-1/sprints/s28.md#one-restart-scenario) checks master and child startup from the journal. [S29](epic-1/sprints/s29.md#evidence) compares import, master reopen and child load with a saved base. The owner decided on 14 December 2026 to load one root image with a bulk index build and a checkpoint from the arena. The owner raised startup again on 13 December 2026. Preserve read latency and write targets. |

### Q80. Two shifts the criterion of an ARM64 run cannot see

| | |
| --- | --- |
| **Found** | 5 December 2026, the second ARM64 run of Epic 1, sprint S25F |
| **Question** | The criterion of an ARM64 run takes its margins from the gauge G, a second build of the parent P at the same commit. The band of a rate is the largest ratio between G and P, at least 1.03; the threshold of a bytes line is the largest difference between them, at least 0.5 B. Two shifts escape that gauge. (1) G is the same binary as P, so the band holds the noise of the machine and of the run, but not a shift that comes only with a different binary, such as the placement and alignment of hot code. In S25F's second run three speed lines fell to 0.963–0.968, at the band's floor. Two of them run no code the sprint changed, and the third runs a path the sprint made cheaper. All three had been above 1 in the first run. (2) With 8 callers, the managed bytes per write move with the throughput on the same build, and a quiet machine keeps G and P in one regime. On the workstation, index-writes with 6 indexes and 8 callers that replace changing every key allocated 288.0 to 288.1 B per write at 106,000 to 130,000 writes a second on both builds. At 44,000 to 56,000, H allocated 288.6 to 288.7 and P mostly 288.1, once 288.7. Loaded, at about 20,000, P allocated up to 289.6 and H up to 290.0. On ARM64 that line rose 0.6 B against a threshold of 0.5, with no allocation the change added per write. The planner accepted all four lines ([record of S25F](epic-1/sprints/s25f.md#record)). How should the method tell such shifts from a cost the change causes? |
| **Until answered** | The criterion stands as written. The planner judges a line that falls or rises by it, with its reason per line, as S25F's were judged. |
| **Decides** | The planner, with the harness items of [S41](epic-1/sprints/s41.md). |

### Q82. One separator rule for every split between two keys

| | |
| --- | --- |
| **Found** | 5 December 2026, the architect's review after Epic 1, sprint S25F |
| **Question** | Only a split at the insert point between two keys writes its separator under the edge identity, so that a search from the start of the key after it descends once ([ordered index](../design/ordered-index.md), "Writes", the separator of a split). A split in the middle and an append that fall between two keys still take the first entry of the second leaf as the separator, and such a search descends into the first leaf, lands after its last entry and descends again at the fence. In a unique index that is every boundary of two leaves. One rule, "a separator between two different keys carries the edge identity", would remove that second descent and a branch of `OrderedTree`. It changes what the engine writes and how many descents a read makes. Against it: an entry at the end of a leaf below a separator of its own key would then arise only from a split between two entries of one key, in a unique index only inside a write batch that inserts the new owner of a key before it removes the old one, with the split exactly between them. Seven tests build that layout through one helper, and the branch of the lazy search for it must stay tested. Is the read gain worth the change, and can the layout still be built deterministically? |
| **Until answered** | The separators are written as S25F writes them. |
| **Decides** | The architect's review at the end of stage 7, as [B28](refactoring.md): whether the change is worth it. Then a measurement of `index-search`, with `index-build` (ascending) and `index-writes`, in the refactoring sprint that makes it. [S25Q](epic-1/sprints/s25q.md#record), where the measurement was placed first, did not make it. |

### Q88. How should a forwarded lookup handle more than Int32.MaxValue UTF-8 bytes in one part?

| | |
| --- | --- |
| **Found** | 13 December 2026, [S25K](epic-1/sprints/s25k.md), tracing the scalar codec at `1929ab8e`. |
| **Question** | A well-formed lookup of 715,827,883 copies of U+0800 would require 2,147,483,649 UTF-8 bytes. No stored key could match it. Should a child support the full lookup range on the wire, or should the contract specify a common rule for both roles? |
| **Until answered** | Keep the existing per-part encoding. At the master `WriteExecutor.TryPrepare` accepts a missing, unconditional delete as a no-change write. A child first calls `Forwarder.Request`. The UTF-8 byte count in `PrimaryKeys.WriteKey` cannot represent this input, and the reader requires a nonnegative Int32 count. The child can therefore fail before sending. This is a source and size analysis. No multi-gigabyte input was allocated. |
| **Decides** | The owner with the planner. A new public limit needs the owner's approval. |

### Q91. Should recovery detect a base row replaced by another with the same count?

| | |
| --- | --- |
| **Found** | 18 December 2026, by the breaker of [S33F](epic-1/sprints/s33f.md) step 1. |
| **Question** | Recovery compares the count of each entity type after the replay with the count saved at the base position, plus the inserts and less the deletes of the replayed journal. A store that loses the row of one entity and keeps the row of one deleted before the position leaves every count right, and the master opens Ready with the wrong entities. Should recovery detect that too? |
| **Until answered** | Accepted as the limit of S33F part 1 (the planner, 18 December 2026): the brief prescribed the count and named this case as the one it cannot catch. `docs/decisions/checkpoint-and-journal.md` says a base that lost or gained a row that changes the count of its entity type never opens, and that a substitution which keeps every count is not detected yet. `SubstitutedRowProbes` stays in the tree, skipped with that reason. |
| **Planned** | Beside each count, an order-independent digest of the root IDs of that entity type, adjusted by every insert and delete as the count is, saved with the base at its position and adjusted by the replayed journal; recovery compares it after the replay. Cost: one hash and one addition per insert and delete on the publishing thread, one digest per entity type in the stored base, and at recovery one hash per loaded root and per replayed effect. A fuzzy base is read while writes go on, so the digest, like the count, has to be the one of the saved position, not one computed from the rows read. |
| **Decides** | Placed in [S36](epic-1/sprints/s36.md) by the planner on 21 December 2026, after [the review of that day](epic-1/decisions.md#the-review-of-21-december-2026): a restore validates a store, and the digest is part of that validation. |

### Q96. A child's status request waits for a write

| | |
| --- | --- |
| **Found** | 20 December 2026, by an implementer of [S33FL](epic-1/sprints/s33fl.md). |
| **Question** | The master answers a child's request for the status of an operation through `StatusAsync`, which takes the lock of the writes in both modes. During a long write the child gets no frame for it until the write ends. That request is the natural next call after `IndeterminateOutcome`. Should it answer without the lock, as the heartbeat now does? |
| **Until answered** | Nothing changes. A status request still has its own deadline and fails at it. |
| **Decides** | The planner, with [S34](epic-1/sprints/s34.md), which owns reconnect and the status of an operation after a loss. |

### Q98. A close waits for a checkpoint's attempt to reach its deadline

| | |
| --- | --- |
| **Found** | 20 December 2026, by the breaker of [S33FL](epic-1/sprints/s33fl.md). |
| **Question** | A close cancels an attempt of a checkpoint that a caller started, but not one of the background worker. That one ends at its deadline, so a close of a master whose store hangs takes up to `PersistenceAttemptTimeout`. `AttemptDeadlineProbes` states that. Should the close cancel it as well? |
| **Until answered** | Nothing changes. The close completes within the attempt timeout. |
| **Decides** | The planner, at the architect's review at the end of stage 7. |

### Q106. What does the README inside a package say on nuget.org?

| | |
| --- | --- |
| **Found** | 22 December 2026, by the technical writer of [S03 of Epic 2](https://github.com/andrton/Moltaro.Lattice/blob/b26e0ee4e45f28effb1dd74c241d63134aac1624/docs/work/epic-2/sprints/s03.md), which made the Identity package packable. |
| **Question** | Every package carries the repository `README.md` (`src/Directory.Build.targets`). On nuget.org its links do not resolve, because all of them are relative: a reader of `Moltaro.Lattice.AspNet.Identity` there cannot reach the Identity guide. Its text also speaks to a reader of the repository: "The first release is pending: until then use a project reference", and the quick start references `src/…csproj`. From the first push both are wrong there. Should the README a package carries use absolute links to the tagged commit, or should each package carry a short README of its own, and which step of the release brings it up to date? |
| **Until answered** | Every package carries the repository README as it is. Nothing is published before the first release, which is the owner's. |
| **Answers** | Recommended: one short package README, kept in `src`, with absolute links to the documents on GitHub, and a step of the release in [branches and releases](branches.md#releases) that checks it. Or absolute links in the repository README. |
| **Until when** | Before the first release. |
| **Decides** | The owner, with the planner of Epic 1, who keeps the release procedure. |

### Q107. How does a durable master say that a write is not there?

| | |
| --- | --- |
| **Found** | 29 December 2026, by [S34D](epic-1/sprints/s34d.md#record). |
| **Question** | After `IndeterminateOutcome` an application looks up its write. On a durable master `Unknown` stands for "the store does not have it" and for "the store could not be asked", so the application cannot tell whether the write is absent. Should an absent write have an answer of its own? |
| **Until answered** | Nothing changes. The [guide on locks](../guide/advisory-locks.md) leads around it: compare the data before making the edit again. |
| **Until when** | Before the close of Epic 1. |
| **Decides** | The planner of Epic 1. |

### Q108. What does a master do when a call to its store never returns?

| | |
| --- | --- |
| **Found** | 31 December 2026, in CI: a close of a master whose store was cut did not end. The cause in Npgsql is known, and the provider avoids it ([engine contract](../design/milestone-1-engine-contract.md), "How a failure of the store ends"). |
| **Question** | The engine ends a call to its store by the token of the call, and waits for as long as the provider does not return. A driver or a provider that never returns, for whatever cause, therefore stops the master without a word. One such case is known and not mended: a send that stalls over TLS. The gravest part is that it then goes on answering reads while a second master writes. Should the engine end the wait itself? |
| **Measured** | A commit of 8 MiB was made to hang in Npgsql, on Linux x64 and ARM64, with a check of the leadership every second. At 21 s of the run the master was `Ready`, without a reason and with no failed checkpoint; the commit and a write behind it had not ended, and a write behind it whose caller cancelled had. A second master, started then, opened the store within 0.1 s and changed an entity. At 30 s, and each time it was asked up to 120 s, the first master was still `Ready` and gave the old value of that entity, the second the new one. The first was closed at 120 s, and its close had not ended at 180 s. In a run of its own, a close whose save hung had not ended after 121 s. |
| **Over TLS** | Shown on Windows, for the call alone, against a scripted server that took the first 64 KiB of a batch and then read no more; the token of the call fired 0.5 s later. Over TLS a batch of 32 MiB and one of 1 MiB had not ended after 8 s, and in a run that waited longer one of 32 MiB had not after 20 s. One of 100 KiB had ended after 0.5 s, and so had one of 32 MiB over a plain connection. Those that hung ended once the server reset the connection. By reading: Npgsql says goodbye over TLS before it closes the socket, and that message waits behind the stalled one. The master then stands as in the run of the hanging commit above. |
| **Read, not run** | A save that hangs in the background of a running master: no failure is counted and no later checkpoint starts, so the journal grows, and a close waits for it. The save holds the connection that creates the partitions of the journal as well, so a commit fails once those that exist are used up, after about 131,072 commits or more. Until then the master writes and leads as before. |
| **Until answered** | Answered for a commit, a lookup, a removal of receipts, a confirmation of the leadership and the calls of a checkpoint: the engine gives the call up at the end of its attempt ([engine contract](../design/milestone-1-engine-contract.md), "A call that does not return"). A close waits for none of them without a bound, and the PostgreSQL provider ends its part of a close by the deadline of the close. For an open nothing has changed: one that hangs has to be ended with its process, and a new master opens the store. The guide on hosting and the provider's documentation say so for TLS. Nor has the engine a bound yet for a provider whose close never returns. |
| **Answers** | To look at first: a master whose call to the store has not returned by its bound faults itself. It then answers no read beside a second master, the writes behind the call get their end, and no memory has to be given up that the driver may still read. [S34E](epic-1/sprints/s34e.md) builds it, after S25Q. |
| **Until when** | Before the first release. |
| **Decides** | The planner. |

### Q109. Should a child say why it has no master?

| | |
| --- | --- |
| **Found** | 31 December 2026, during [S25Q](epic-1/sprints/s25q.md). |
| **Question** | A child that lost its master refuses a write and an advisory lock with `Unavailable`, and does not say why it could not connect again. While the child still serves its data, `FollowingLoop.Failed` drops the failure of an attempt. The refusals are made in `Forwarder.NoMaster` and in `AdvisoryLocks`, which do not see the loop. Should they carry the last failure? |
| **Until answered** | Nothing changes. The local status gives a reason, such as `ConnectionLost`, and not the failure of the last attempt. |
| **Answers** | A field that keeps the last failure until the child is back, given as the inner exception of both refusals. |
| **Decides** | The planner. |

### Q110. Does a master go on when a group sent again loses its connection after the recovery?

| | |
| --- | --- |
| **Found** | 31 December 2026, during [S34E](epic-1/sprints/s34e.md). |
| **Question** | A commit loses its connection and its group is sent again. That commit makes progress for longer than `PersistenceRecoveryTimeout` and then loses its connection too. The window has ended, so the master becomes `Faulted` without asking the store once more, although the store may be alive. Should it stay `Ready`? |
| **Until answered** | It becomes `Faulted`, as before S34E, and `ResentGroupTests` states it. It takes one group that needs more than 30 seconds, some 37 MB at 10 Mbit/s, cut after an earlier loss. `SilenceAfterAnAnswerTests` states the same rule, that a window without an answer ends the master, for a store that answered last just before the end of a window. If the rule changes, both tests change. |
| **The more common case** | Added on 1 January 2027: a small write on a store that comes and goes ends the same way, without a commit of 30 seconds. An answer inside the window does not move its end. In one run the store said 20.9 seconds after the start that the master leads, and the master was `Faulted` at 44.0. In another it answered at 37.8 seconds, and the master was `Faulted` at 47.9. The guide covers it with the two short outages that can count as one. |
| **Answers** | S34E made the silence of the store a time of its own. So the end of the window could tell the callers and leave the master `Ready`, and the silence alone would stop it. |
| **Decides** | The planner, before the first release. |

### Q111. Does a Faulted master keep its children connected?

| | |
| --- | --- |
| **Found** | 1 January 2027, during [S34E](epic-1/sprints/s34e.md). |
| **Question** | A master that becomes `Faulted` leaves the connections of its children open and goes on sending heartbeats. Only a fault whose retirement is uncertain ends them (`EngineDatabase.Fault`). So a child stays `Ready` and `Connected`, without a reason, and answers from the old data until the master is closed. The holder of an advisory lock on a child is not told that its lock is gone, while another master may have granted the same name. Should the fault end the connections? |
| **Until done** | Nothing changes. The guide says it as it is, and says to close a Faulted master at once. |
| **Decided** | By the planner on 1 January 2027: yes. `Connected` says that the child follows its master, and a Faulted master publishes nothing any more. A fault ends the connections as a close does, and a forwarded write under way keeps its outcome first. The child becomes `Disconnected`, goes on reading and looks for its master, and its holders hear that their locks are gone. |
| **Where** | S34F, a sprint of its own after S34E and before S34C. It takes [Q109](#q109-should-a-child-say-why-it-has-no-master) along. |

Answered entries are kept in the [answered questions](open-questions-answered.md).
