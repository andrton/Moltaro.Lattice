# Answered questions

The entries of the [open questions](open-questions.md) that have been answered, moved here
unchanged on 18 December 2026. Each says who answered it and where its rule now lives. How an
entry is written and answered is in [how the register is used](open-questions.md#how-it-is-used).

### Q82. One separator rule for every split between two keys

| | |
| --- | --- |
| **Found** | 5 December 2026, the architect's review after Epic 1, sprint S25F |
| **Question** | Only a split at the insert point between two keys writes its separator under the edge identity, so that a search from the start of the key after it descends once ([ordered index](../design/ordered-index.md), "Writes", the separator of a split). A split in the middle and an append that fall between two keys still take the first entry of the second leaf as the separator, and such a search descends into the first leaf, lands after its last entry and descends again at the fence. In a unique index that is every boundary of two leaves. One rule, "a separator between two different keys carries the edge identity", would remove that second descent and a branch of `OrderedTree`. It changes what the engine writes and how many descents a read makes. Against it: an entry at the end of a leaf below a separator of its own key would then arise only from a split between two entries of one key, in a unique index only inside a write batch that inserts the new owner of a key before it removes the old one, with the split exactly between them. Seven tests build that layout through one helper, and the branch of the lazy search for it must stay tested. Is the read gain worth the change, and can the layout still be built deterministically? |
| **Until answered** | The separators are written as S25F writes them. |
| **Decides** | The architect's review at the end of stage 7, as [B28](refactoring-archive.md#left-by-s25q-31-december-2026): whether the change is worth it. Then a measurement of `index-search`, with `index-build` (ascending) and `index-writes`, in the refactoring sprint that makes it. [S25Q](epic-1/sprints/s25q.md#record), where the measurement was placed first, did not make it. |
| **Answered** | By the planner on 2 January 2027, after the [architect's review](refactoring-archive.md#architects-review-after-s34f-2-january-2027): no. The rule removes one condition, makes two writers build a separator they now copy, and gains one descent in the 1.6 % of searches that land at the end of a leaf. |
| **Where the rule lives** | The [ordered index](../design/ordered-index.md), "Writes", the separator of a split, unchanged. |

### Q111. Does a Faulted master keep its children connected?

| | |
| --- | --- |
| **Found** | 1 January 2027, during [S34E](epic-1/sprints/s34e.md). |
| **Question** | A master that becomes `Faulted` leaves the connections of its children open and goes on sending heartbeats. Only a fault whose retirement is uncertain ends them (`EngineDatabase.Fault`). So a child stays `Ready` and `Connected`, without a reason, and answers from the old data until the master is closed. The holder of an advisory lock on a child is not told that its lock is gone, while another master may have granted the same name. Should the fault end the connections? |
| **Until done** | Nothing changes. The guide says it as it is, and says to close a Faulted master at once. |
| **Answered** | By the planner on 1 January 2027: yes, and [S34F](epic-1/sprints/s34f.md) built it. `Connected` says that the child follows its master, and a Faulted master publishes nothing any more. A fault ends the connections as a close does, and each child first hears the outcome of every write it has forwarded. The child becomes `Disconnected` with `MasterClosed`, goes on reading and looks for a master, and its holders of advisory locks hear that their locks are gone. A connection that has not ended after `SlowPeerTimeout` is reset. The store is released beside that and waits for no child. |
| **Where the rule lives** | The [engine contract](../design/milestone-1-engine-contract.md#a-connection-on-the-master), "The end of the master" and "Why Closed is true when it is sent", and the guide on [hosting](../guide/hosting.md#when-postgresql-cannot-be-reached). |

### Q109. Should a child say why it has no master?

| | |
| --- | --- |
| **Found** | 31 December 2026, during [S25Q](epic-1/sprints/s25q.md). |
| **Question** | A child that lost its master refuses a write and an advisory lock with `Unavailable`, and does not say why it could not connect again. While the child still serves its data, `FollowingLoop.Failed` drops the failure of an attempt. The refusals are made in `Forwarder.NoMaster` and in `AdvisoryLocks`, which do not see the loop. Should they carry the last failure? |
| **Until answered** | Nothing changes. The local status gives a reason, such as `ConnectionLost`, and not the failure of the last attempt. |
| **Answers** | A field that keeps the last failure until the child is back, given as the inner exception of both refusals. |
| **Decides** | The planner. |
| **Answered** | By the planner on 1 January 2027: yes, and [S34F](epic-1/sprints/s34f.md) built it. When the last attempt did not reach a master, its failure is the inner exception of both refusals, until the child is back. An attempt that a master answered with a refusal clears it, and the status gives the reason then. The status itself stays as it was. |
| **Where the rule lives** | The [engine contract](../design/milestone-1-engine-contract.md#reaching-the-master), "Reaching the master", and the guide on [master and children](../guide/replication.md#when-a-child-does-not-come-back). |

### Q108. What does a master do when a call to its store never returns?

| | |
| --- | --- |
| **Found** | 31 December 2026, in CI: a close of a master whose store was cut did not end. The cause in Npgsql is known, and the provider avoids it ([engine contract](../design/milestone-1-engine-contract.md), "How a failure of the store ends"). |
| **Question** | The engine ends a call to its store by the token of the call, and waits for as long as the provider does not return. A driver or a provider that never returns, for whatever cause, therefore stops the master without a word. One such case is known and not mended: a send that stalls over TLS. The gravest part is that it then goes on answering reads while a second master writes. Should the engine end the wait itself? |
| **Measured** | A commit of 8 MiB was made to hang in Npgsql, on Linux x64 and ARM64, with a check of the leadership every second. At 21 s of the run the master was `Ready`, without a reason and with no failed checkpoint; the commit and a write behind it had not ended, and a write behind it whose caller cancelled had. A second master, started then, opened the store within 0.1 s and changed an entity. At 30 s, and each time it was asked up to 120 s, the first master was still `Ready` and gave the old value of that entity, the second the new one. The first was closed at 120 s, and its close had not ended at 180 s. In a run of its own, a close whose save hung had not ended after 121 s. |
| **Over TLS** | Shown on Windows, for the call alone, against a scripted server that took the first 64 KiB of a batch and then read no more; the token of the call fired 0.5 s later. Over TLS a batch of 32 MiB and one of 1 MiB had not ended after 8 s, and in a run that waited longer one of 32 MiB had not after 20 s. One of 100 KiB had ended after 0.5 s, and so had one of 32 MiB over a plain connection. Those that hung ended once the server reset the connection. By reading: Npgsql says goodbye over TLS before it closes the socket, and that message waits behind the stalled one. The master then stands as in the run of the hanging commit above. |
| **Read, not run** | A save that hangs in the background of a running master: no failure is counted and no later checkpoint starts, so the journal grows, and a close waits for it. The save holds the connection that creates the partitions of the journal as well, so a commit fails once those that exist are used up, after about 131,072 commits or more. Until then the master writes and leads as before. |
| **Answered** | By the planner on 31 December 2026: yes, the engine ends the wait itself, and [S34E](epic-1/sprints/s34e.md) built it. A call that makes no progress for `PersistenceAttemptTimeout` is given up, whatever the driver does with it. The master then takes its store back over a new connection, or it becomes `Faulted` and answers nothing any more: by default 35 to 45 seconds after the last word of the store, and until then its reads can be old. Every write has its outcome, a save given up fails its checkpoint and not the master, and an open and a close end too. What a commit or a save was lent stays in memory until the driver returns. |
| **Where the rule lives** | The [decision on one master](../decisions/replication-and-hosting.md#q15-configured-master-and-child-connection), amended on 31 December 2026, and the [engine contract](../design/milestone-1-engine-contract.md), "A call that does not return", "The calls of an open and of a close" and "How the bounds of one durable write combine". |

### Q97. Two failures of `BatchMemberChargeTests` that were not reproduced

| | |
| --- | --- |
| **Found** | 20 December 2026, in a load on the workstation during [S33FL](epic-1/sprints/s33fl.md). |
| **Question** | Twice, `BatchMemberChargeTests` ended `Unavailable` after 30.1 s. The 30 s is a silence or slow-peer timeout. The heartbeat cause of failure 3 does not explain it. It did not fail in 372 runs on the workstation afterwards, nor in the 32 loaded engine suites on the ARM64 machine. That load also exhausted the workstation's ephemeral ports, which could explain it. What was its cause? |
| **Until answered** | Nothing changes. A failure of it in CI or on the ARM64 machine stops the merge until its cause is found. |
| **Decides** | The coordinator of the sprint in which it fails again. |
| **Answered** | By the planner on 31 December 2026, from the output of that day, which had been kept: a fault of the test, not of the engine. Ruled out are the used-up ports and a stranger that reaches a link of the test before its child: the test that failed has no link, and its child had opened. Both failures are `A_forwarded_batch_refused_at_its_first_frame_keeps_its_members_charged_until_its_send_ends_and_returns_to_rest`, at `913a826f`. The commit of its child ended `Unavailable` where `WriteRejected` was expected. The test holds the thread that sends for the child, to see what a request still being sent is charged. At that commit the child took writes just before the task that follows its master began, and that task started the sender on its own thread before it read anything. A commit queued before the task began was sent at once, so the test held the only thread that would have read the refusal, and after 30 s the write ended at its `SlowPeerTimeout`. Forced on Windows Server 2025, Windows 11 and Linux, with the commit queued before that task: at `913a826f` it ended `Unavailable` after 30 s in 9 of 9 runs, and without the hold of the test it was refused at once with `WriteRejected`; at `67cf786e` it was refused at once in 9 of 9, with the hold too. The kept output does not show that the task began late on that day; this is concluded from the same assertion, error and time. Mended by `2f674abc` ([S34](epic-1/sprints/s34.md), part 4C): after a load the sender starts while the child catches up, before the child takes a write, and it sends none before the child has begun to follow, so holding it no longer holds the reading. |

### Q103. Should a write batch check an entity it does not change?

| | |
| --- | --- |
| **Found** | 21 December 2026, by the planner of [Epic 2](https://github.com/andrton/Moltaro.Lattice/blob/b26e0ee4e45f28effb1dd74c241d63134aac1624/docs/work/epic-2/README.md#what-a-trial-of-the-stores-showed), with throwaway stores at `df3613a1`. |
| **Question** | An application adds a user to a role: it writes a membership and the user in one batch. Another caller deletes the role meanwhile, with the memberships it finds; on a child that lags it misses those the child has not applied yet. Both writes succeed, and a membership of a role that does not exist stays. If a role is later created with the same id, the user is in it, though nobody added them. A relational database refuses this with a foreign key. A batch has no operation that says "only if this role still exists". An update requires its entity, but one without commands is refused as empty, and one that assigns a field its own value changes the version of the role, so every new member would make an administrator's open edit of the role stale. Removing an absent member of a Set would serve, since it changes nothing, but only for an entity type that has such a field; a role has none. Should a batch take a condition on an entity it does not change, such as "this entity exists" or "this entity has this revision"? |
| **Until answered** | The Identity stores delete the memberships of a role with the role, and a read skips a membership whose role is absent. What remains needs both the race and a role created again under an old id. Identity generates a new id for every role, unless the application sets one. |
| **Answers** | Add such a condition to `ILatticeWriteBatch`: a change of the public contract, the wire format and the journal of requests, for every application whose entities depend on each other. Or leave it: an application takes an [advisory lock](../guide/advisory-locks.md) around both operations. The planner of Epic 2 recommends to decide it before the first release, because it changes the protocol, and does not need it for its own acceptance. |
| **Until when** | Before [S35](epic-1/sprints/s35.md), which verifies batches across a cluster. The planner of Epic 1 brings it to the owner no later than the contract of [S25Q](epic-1/sprints/s25q.md); a condition the owner accepts gets a sprint of its own between the two. Placed on 21 December 2026. |
| **Decides** | The owner, with the planner of Epic 1. |
| **Answered** | By the owner on 30 December 2026: a batch takes such a condition. [S34C](epic-3/sprints/s34c.md) adds it, in Epic 3 since 1 January 2027. The rule is in the [document model](../decisions/document-model.md#atomic-writebatch-within-one-database). |

### Q85. Equality over a wide secondary index

| | |
| --- | --- |
| **Found** | 12 December 2026, review of the schema and `IndexKey.Equal` at `97cbaeb8`. |
| **Question** | The schema admits more fields than a full equality key can express. How should callers search all fields without adding allocation to the one-to-four-field path? Test typed and named searches, uniqueness, nullable fields, a range, and four, five and six fields. |
| **Until answered** | Four leading equalities and an optional range on the next field. Equal inclusive bounds cannot stand for a null. This concerns secondary indexes, independent of composite primary keys. |
| **Decides** | The owner with the public search contract of [S25Q](epic-1/sprints/s25q.md). |
| **Answered** | By the owner on 30 December 2026, with the contract of [S25Q](epic-1/sprints/s25q.md#the-contract): `IndexKey.ThenEqual` gives a value to each further field, up to the width of the index. `Equal` of one to four values stays free of allocation. The rule is in [index access](../decisions/index-access.md). |

### Q95. A connection in its handshake breaks a reading at rest

| | |
| --- | --- |
| **Found** | 20 December 2026, by an implementer of [S33FL](epic-1/sprints/s33fl.md). |
| **Question** | Once in about 10,000 runs under load, `TextMetadataMigrationTests` found 400 B held on the master beyond its charge at rest. A raw connection that sends nothing to a test's master gives exactly that: the two buffers of a handshake, which are held and, by design, not charged. The test's own child does not open such a connection there, so the likely source is a foreign peer reaching a reused port. Should a reading at rest exclude connections in their handshake, or should tests listen where no foreign peer can reach them? |
| **Until answered** | Nothing changes. One such source is known and gone since S33FL: a flood in `DatabaseNameProbes` dialed ports at 127.0.0.1 that its master had freed, and reached another test's proxy. If it appears in a loaded round of the final head of S33FL or in CI, it stops that merge. |
| **Decides** | Placed in [S34T](epic-1/sprints/s34t.md) by the planner on 21 December 2026: every test listens on an address of its own, where no foreign peer reaches it. |
| **Answered** | By the planner on 21 December 2026, done in [S34T](epic-1/sprints/s34t.md#record) on 30 December: the second answer. Every socket of a test that listens has an address of 127.0.0.0/8 of its own, which nobody else has or had, and each process of the tests claims a block of them. The two buffers of a handshake stay held and not charged, and a reading at rest does not exclude them. The rule is in the [test lanes](epic-1/test-lanes.md), "An address of its own". |

### Q102. Does an enumeration or a view end under writes that never pause?

| | |
| --- | --- |
| **Found** | 21 December 2026, by the implementer of [S33S](epic-1/sprints/s33s.md#study-and-decisions-of-step-1). |
| **Question** | An enumeration ends only after a round at an unchanged sequence (`EntityTable`, the end of the table; [arena protocol](../design/arena-protocol.md), "An enumeration"), and a view confirms a miss only by a sample of the clock unchanged since it looked. Under a writer that never pauses, to any entity type, either may wait without end, as a search with an Offset did before S33S. Does each need its quiet round for correctness, and if so, how does it end within a bound? |
| **Until answered** | Nothing changes. Neither has failed in a test. |
| **Decides** | Placed by the planner in [S33E](epic-1/sprints/s33e.md) on 21 December 2026. |
| **Answered** | By the planner on 22 December 2026, in [S33E](epic-1/sprints/s33e.md#record), from the studies of the sprint: neither needs its quiet round. An enumeration ends with the round that walks to the end of its table and skips every lifetime inserted after it began, so it takes at most a step for each entity present at its start and each insert of a write prepared and not yet published then, whatever is written meanwhile; a view looks its key up once. The rules are in the [arena protocol](../design/arena-protocol.md), "An enumeration" and "What a read sees". |

### Q92. Does a view confirm a miss, or only a test say so?

| | |
| --- | --- |
| **Found** | 19 December 2026, by the code review of [S33F](epic-1/sprints/s33f.md) step 2. |
| **Question** | After a wait for a position, a read by key looks its key up once: an insert publishes its index entry before its position, so one lookup finds every key inserted up to that position. `TryView` still looks again when a write was published during its lookup, so it also finds a key inserted after it began. `ViewPositionTests.A_view_retries_a_negative_lookup_if_the_position_changes_before_it_can_confirm_a_miss` asserts that retry, and no decision record or the engine contract states it; an engine test has to state an invariant of one of them. Is the view's stronger rule a guarantee? |
| **Until answered** | Nothing changes (the planner, 19 December 2026). The retry stays, and `docs/design/arena-protocol.md` says that the test is its only reason. |
| **Answers** | Either a decision record states the stronger rule, and a read by key gets it too, which costs a read of an absent key a second lookup when a write was published during the first; or the test and the retry go, in a sprint that changes behavior, and a view and a read by key look up once alike. |
| **Decides** | The planner, at the architect's review at the end of stage 7. |
| **Answered** | By the planner on 22 December 2026, in [S33E](epic-1/sprints/s33e.md#record): the second answer. The retry and its test are gone, and a view looks its key up once, as a read by key does; a miss is its answer. The rule is in the [arena protocol](../design/arena-protocol.md), "What a read sees". |

### Q101. Should one child hold only a share of the replies the master owes?

| | |
| --- | --- |
| **Found** | 21 December 2026, by the study of [S33S](epic-1/sprints/s33s.md#study-and-decisions-of-step-1). |
| **Question** | Since S33S a master charges the replies it owes a child to the instance budget and stops reading from that child while the budget is full. One child that sends requests and reads nothing can therefore hold the whole budget for about its `SlowPeerTimeout`, 30 s by default; meanwhile a write on the master that needs memory is refused. Should each connection have a share of its own, beyond which only its receiver waits? |
| **Taken** | No share per connection, as the brief designs it. The bound ends a peer once the time its reading pauses while the master's sends wait, less the time when that is not so, reaches `SlowPeerTimeout`. So the exposure lasts about `SlowPeerTimeout` for a peer that reads nothing or a trickle, and longer for one that reads in part. A peer for which both hold less than half of the time is never ended by this bound; the budget alone limits it. The replication port requires a trusted network. |
| **Answered** | By the owner on 22 December 2026: no share per connection, as taken. The ending of a peer at `SlowPeerTimeout` and the budget are enough, and the database adds no limit beyond a real resource; the replication port requires a trusted network. A child that stalls in the middle of a request is a separate case, which [S34](epic-1/sprints/s34.md) takes up. The rule is stated in the [engine contract](../design/milestone-1-engine-contract.md), "A pause of the reading". |

### Q105. May an application put the current version into an outdated user that has a kept change?

| | |
| --- | --- |
| **Found** | 21 December 2026, by the implementer of [S01 of Epic 2](https://github.com/andrton/Moltaro.Lattice/blob/b26e0ee4e45f28effb1dd74c241d63134aac1624/docs/work/epic-2/sprints/s01.md), and again by its reviewer. |
| **Question** | A recovery code is redeemed with one copy of a user, a validator refuses the save, and the shorter list of codes stays kept. Another request redeems a second code. If the application then copies the current `ConcurrencyStamp` into its old copy before it saves, the save passes, and the kept list makes the second code valid again. The store could remember the version a kept change was made at and refuse the save. |
| **First answer** | No check: an application that replaces the version asks for its old copy to win. The review showed that this reaches another user. A removal of an external login is kept unsaved in one store; the same object is saved through a second store, which removes the login; another user adds that login; the first store then saves, and deletes or takes over what is now the login of the other user. |
| **Answered** | By the planner of Epic 2 on 21 December 2026: the store checks it. It remembers the version the object had at the first kept change and reports a concurrency failure when the object holds another one at the save. An object without kept changes is saved with the version it holds. The rule is in the [design of the stores](../design/identity-stores.md#the-kept-changes), and the [Identity guide](../guide/identity.md#one-user-one-copy) says what an application sees. |

### Q104. Does a change of a user see the changes kept before it?

| | |
| --- | --- |
| **Found** | 21 December 2026, by the independent reviewer of [S01 of Epic 2](https://github.com/andrton/Moltaro.Lattice/blob/b26e0ee4e45f28effb1dd74c241d63134aac1624/docs/work/epic-2/sprints/s01.md). |
| **Question** | A validator refuses a user after an external login was added to it, so the login stays kept and is not stored. The application then removes that login from the same object. The brief lets only the lookups of a token and of a membership see what is kept. A store that follows it literally finds no login in the database to remove, reports success, and the same save stores the login: whoever holds that account can sign in. A claim behaves the same way. |
| **Until answered** | Taken by the coordinator of S01: a change is applied to the state that the changes kept before it for the same object left. A login or a claim that was added and never saved is removed or replaced like a stored one, and one whose removal is kept is absent. Lists and searches still read the database only. |
| **Answered** | By the planner of Epic 2 on 21 December 2026: as taken. The removal of a login or a claim that a user no longer wants wins over an addition that was never saved. Where this departs from the relational stores, it is the safer side. The rule is in the [design of the stores](../design/identity-stores.md#the-kept-changes). |

### Q100. Does a durable store keep the .NET class of an entity type?

| | |
| --- | --- |
| **Found** | 21 December 2026, by [the review of `fb205359`](epic-1/decisions.md#the-review-of-21-december-2026). |
| **Question** | The saved schema holds each entity type's `ClrType` (`SchemaBinaryFormat`), and a master opens a store only with a schema equal to the saved one, byte for byte (`DurableCatalog`). An application that moves `MyApp.User` to another namespace cannot open its store with the new schema. Without the schema, it loads the old name, and `Set<User>()` fails. Until the offline migration of [S37](epic-3/sprints/s37.md) exists, the same holds for a new field or index. The Identity package writes the application's user class into `ClrType`, so moving that class locks the user store. |
| **Answered** | By the owner on 21 December 2026: the store keeps no class. A class name is not an identifier: a class may move between namespaces or be renamed. What identifies an entity type and its fields is the numeric identity the schema declares for each, and the class is bound to its entity type when the instance opens, from the schema the application supplies. The layouts still have to be equal. [S37](epic-3/sprints/s37.md) makes the change. |

### Q99. Does a frozen child keep its advisory locks?

| | |
| --- | --- |
| **Found** | 21 December 2026, by [the review of `fb205359`](epic-1/decisions.md#the-review-of-21-december-2026). |
| **Question** | A master reads a child's stream with no deadline, an idle child sends nothing, and no socket has a keepalive. A child whose host dies keeps its grants until TCP gives up, about 15 minutes on Linux. A child whose process is frozen (a suspended VM, a debugger) keeps its grants without end, because its kernel keeps acknowledging. [S34](epic-1/sprints/s34.md) gives the master a deadline on a child's stream and the child a liveness frame. The question is whether a frozen child, which sends no liveness frame, loses its grants. If it does, a grant becomes a lease, and a caller that holds a lock across a pause longer than the deadline can lose it while it still works. |
| **Answered** | By the owner on 21 December 2026: yes, as the detection of a lost connection, not as a lease the application renews. A child whose stream is silent beyond the liveness deadline is lost, and its grants end as they do on any loss; the application learns it through the loss token of the handle. [S34](epic-1/sprints/s34.md) builds it and amends the [advisory locks](../decisions/advisory-locks.md) decision, which says "There is no lease expiry", with that rule. Done in [S34](epic-1/sprints/s34.md), part 1. |

### Q94. A forwarded write within its deadline refused as expired

| | |
| --- | --- |
| **Found** | 20 December 2026, by the implementer of [S33FL](epic-1/sprints/s33fl.md), in `UpdateBitmapTests` under load. |
| **Question** | A new operation ID is admitted only in its own generation or the next, about 60–120 s (`docs/design/operation-retry-protocol.md`), while a write's deadline and `SlowPeerTimeout` can be much longer. A forwarded write that reaches the master late is refused with `OperationExpired` and never executed, although its deadline has not passed. Is that the behavior an application should get? |
| **Answered** | By the owner on 20 December 2026: no. [S34B](epic-1/sprints/s34b.md) revises the rule and its decision record so that admission honors the write's deadline, and keeps every exactly-once guarantee. Until then the code follows the decision as it stands; in S33FL the master of `UpdateBitmapTests` runs on an operation clock that does not move, since the test does not state the generation window. Done in [S34B](epic-1/sprints/s34b.md#record): an ID is admitted while its generation is open or until the retention that generation began with has passed since its start, and an admitted write never expires before its outcome ([protocol](../design/operation-retry-protocol.md)). Through a child that holds while the child's `SlowPeerTimeout`, the master's and two generations stay within the master's `OperationRetention`, three minutes against fifteen by default; the owner decided on 22 December 2026 that this relation is documented at both options and nothing more is built, and beyond it a write through a child is refused as expired and never executed. |

### Q93. A durable write refused for memory when its group is encoded

| | |
| --- | --- |
| **Found** | 19 December 2026, by the implementer of [S33F](epic-1/sprints/s33f.md) step 3. |
| **Question** | On a Durable master, `WriteCoordinator.EncodeGroup` reserves room under the write lock, after the writes of the group were prepared. It reserves room for the IDs of deleted roots in `UnsavedChanges`, pages of 1,024 IDs freed only by a checkpoint, and it charges the journal buffer of every entry but one with no changes or a single delete (`Journal.Encode`). When the budget refuses either, the write ends at once with `WriteRejected` and `Memory`, without the resolution of a refused write. For the record of IDs that takes about 1,024 deletes in a row with a full budget and no checkpoint, and it refuses a single delete too. This breaks `docs/decisions/write-admission.md`, the amendments of 16 November and 4 December 2026. |
| **Answered** | By [S33G](epic-1/sprints/s33g.md#record), as the planner decided in its planning on 19 December 2026 ([decisions](epic-1/decisions.md#s33g-planning-deleted-ids-past-the-list-and-the-journal-buffer)). The journal charge of a write is reserved as the last step of its preparation and refused through the resolution. Deleted IDs the list cannot hold are recorded as one position, which the checkpoint reads back from the journal. `EncodeGroup` refuses only for the overflow of its counter. The rules live in `docs/design/write-path.md` ("The refusal") and `docs/design/checkpoint-and-load.md` ("Checkpoint"). |

### Q87. Can a failure while notifying writers strand a close?

| | |
| --- | --- |
| **Found** | 12 December 2026, review of `WriteCoordinator.CarryOutDecisions` and `GiveOutcome` at `97cbaeb8`. |
| **Question** | Can a production callback throw between deciding a group and releasing its last operation scope? Exercise the post-decision paths with several outstanding writes, close and a known commit. A test hook that throws there can interrupt completion but does not establish a production trigger. Trace actual throwing boundaries before adding recovery code. |
| **Finding** | A captured application synchronization context can throw while scheduling the continuation of an already decided write and strand close. Reproduced on the parent and the refactoring candidate. See [S27C](epic-1/sprints/s27c.md). |
| **Resolved** | [S27C](epic-1/sprints/s27c.md#record) contains a scheduling exception only after the outcome has been stored. Never retry notification. Preserve the outcome, complete siblings and release every close scope. |

### Q33. What an application sees when the table of root entries is full

| | |
| --- | --- |
| **Found** | 15 November 2026, review of Epic 1, sprint S04 |
| **Question** | The table of root entries ends at 2^31 − 4,096 slots, a limit of its structure and not an option. `RootTable.Add` then throws `InvalidOperationException` and leaves the table as it was. No brief says which error a write of an application gets when the engine reaches that limit, or a retired slot count that makes it nearer; the resource errors of the contract come with S08, S09, S17 and S24 |
| **Prior baseline** | The internal exception stands on the base of S24. The production boundary would need about 96 GiB of root entry payloads. |
| **Decided** | 26 November 2026, the planner. `WriteRejected` with `LatticeLimitEnum.RootSlots = 4` reports exhausted root addresses when no usable slot can be taken. A failed byte reservation for an addressable page or directory remains `Memory`. A released reusable slot can avoid a new reservation, and a permanently retired generation is never reused. A resource-refused batch names no member. A child fails to open with `Unavailable` under controlled pressure. A Ready child pauses with the applicable internal reason and can resume in order when a usable slot or sufficient capacity returns. See [S24](epic-1/sprints/s24.md#contract-boundaries). |

### Q31. Native bytes that no counter of the arena shows

| | |
| --- | --- |
| **Found** | 15 November 2026, implementation of Epic 1, sprint S04 |
| **Question** | A region is 64 KiB and serves one size class. A class that does not divide 64 KiB leaves a tail at the end of each of its regions, at most 2,304 bytes (3.5 %) for the 3,328-byte class; and the free slots of a region that still holds blocks are counted nowhere either. `ArenaCounters` tells live bytes, class slack, free regions and the reserve apart, and neither the tails nor those free slots are in any of them, so the counters do not add up to the native capacity. Do the memory budget (S24), the memory gate (S25) and diagnostics (S39) need them as counters of their own, and is 64 KiB the region size they are judged with? |
| **Prior baseline** | The arena of S04 has the counters its brief names and regions of 64 KiB, the implementer's choice. `Segments` times the segment size is the native capacity obtained; what the named counters do not cover is the tails and the free slots of regions in use |
| **Decided** | 26 November 2026, the planner. Admit the whole capacity of each actual grant at the arena segment size, including the reserve, idle slots and region tails. Charge it once until physical return. Region geometry stays 64 KiB in the standard arena. Internal decomposition reconciles with an independent native allocator ledger for the budget, memory gate and later diagnostics. S24 adds no public counter. See [S24](epic-1/sprints/s24.md#contract-boundaries). |

### Q90. Should the held MemoryOnly completion stay a test seam?

| | |
| --- | --- |
| **Found** | 15 December 2026, the architect's review after S29 at `706b2949`. |
| **Question** | Durable writes have their own path since S29. The asynchronous MemoryOnly completion (`WriteCoordinator.CompletePersistenceAsync`) is now reached only through the `HeldPersistence` test double, which 68 test files and 3 measurement scenarios use to hold a commit. Should it stay as the seam that holds a commit, or should those tests hold a durable provider and the branch go? |
| **Answered** | By the planner on 18 December 2026: the seam stays. It is the one deterministic way the engine tests, 78 files at `fc96c847`, hold a commit, and moving them to a durable provider gains no behavior. Its redundant counter goes in S33FR: `MemoryOnlyPersistence` takes its sequence from the clock, as the durable commit does ([B1](refactoring-archive.md#after-s33-and-s34a)). **Condition:** [S40](epic-3/sprints/s40.md) times the MemoryOnly write path; if the seam's dispatch shows a cost there, Q90 reopens. |

### Q86. How much may connections awaiting Hello hold?

| | |
| --- | --- |
| **Found** | 12 December 2026, review of `ChildListener.Serve` and `ChildConnection` at `97cbaeb8`. |
| **Question** | The master reserves connection buffers before Hello and before capture admission. Measure peak and released charges while many handshakes are pending. Compare delaying large reservations until Hello with limiting concurrent handshakes. Check cancellation, refusal, close and a healthy child alongside stalled handshakes. |
| **Answered** | In [S33](epic-1/sprints/s33.md#public-contract-for-review), without a new public limit; the owner [chose](epic-1/decisions.md#s33-buffers-of-a-connection-before-its-turn) on 15 December 2026 how a connection waits. Until its turn a connection holds only buffers the size of a handshake, about 272 B, not charged; it reserves its full buffers with its load when its turn comes. Each handshake is bounded by the master's wait for the Hello, a third of its `SlowPeerTimeout` since [S34L](epic-1/sprints/s34l.md), each waiting connection by the master's `OpenTimeout`, and their number only by the trusted network the [replication guide](../guide/replication.md#security-of-the-replication-port) requires. |
| **Check** | `StalledHandshakeTests` (1,000 stalled handshakes beside a healthy child, nothing charged), `LoadTurnLineTests`, `MasterTurnTimeoutTests`, `CloseDuringTurnWaitTests` and `IncompleteRequestChargeTests`. |

### Q89. Can a single delete always retain its receipt?

| | |
| --- | --- |
| **Found** | Independent plan review, 13 December 2026. |
| **Question** | [Q70](#q70-a-delete-refused-for-memory-when-the-budget-is-nearly-full) protects a single delete when ordinary memory is full. A delete of an absent key retains a receipt without freeing any entity. Temporary workspace alone cannot cover all those receipts. |
| **Direction** | On 14 December the owner rejected a separate operation-creation step and directed [S26](epic-1/sprints/s26.md) to proceed under the existing guarantees. |
| **Implementation** | All writes get automatic IDs. Charge an initial page at master open and reserve the last slot for one delete. A new direct delete without a slot waits outside the write lock before acquiring its ID. Cancellation or the admission deadline ends the wait without effects. A repeat with a receipt needs no new slot. Reclaim settled receipts after expiry and generation close. Never reuse an outstanding ID or evict promised evidence. See [the retry protocol](../design/operation-retry-protocol.md#identity-and-ownership). |
| **Check** | `OperationPressureTests`, `OperationRecoveryTests` and `DeleteWhenTheBudgetIsFullTests`; for a delete a child forwards, `ForwardedReceiptSlotTests` and `ForwardedDeleteTests` ([S33](epic-1/sprints/s33.md)). |

### Q83. What ends a failed maintenance turn?

| | |
| --- | --- |
| **Found** | 12 December 2026, review of `97cbaeb8`. `EngineDatabase.MaintainAsync` catches cancellation on close. An unexpected exception ends the worker. The instance can still report Ready until close observes the failed task. |
| **Question** | Where can we prove that a failed turn left storage coherent? Inject a failure before a turn and during relocation on a master and a child. Keep normal budget refusals recoverable. If coherence is uncertain, test marking the fault before releasing the writes lock, waking waiters, settling writes by dispatch state, ending replication and preserving the original cause through cleanup. A notification alone does not mark a fault. |
| **Evidence** | No automatic retry of a partially completed move. No ordinary load known to produce this exception. |
| **Answered** | On 13 December 2026 the owner [approved](epic-1/decisions.md#s25d-local-status-and-maintenance-failures) continuing service only with proven consistency. [S25D](epic-1/sprints/s25d.md#failure-boundary-for-q83-and-q84) implements the two outcomes. See the [verification record](epic-1/sprints/s25d.md#independent-and-coordinator-verification). |

### Q84. What if a retirement reservation is wrong?

| | |
| --- | --- |
| **Found** | 12 December 2026, review of `RetiredQueue.Enqueue`, `RetiredMemory` and `MemoryBudget` at `97cbaeb8`. |
| **Question** | A full nonempty ring would overwrite its head in Release if a caller broke the space reservation. Check count addition, growth by doubling and wraparound near the representation limit without allocating giant arrays. Prove refusal before publication and that a violated reservation cannot overwrite a live slot. Check callers during publication and maintenance before adding a throwing guard. Recheck write cost on ARM64. |
| **Evidence** | Direct internal calls reproduced an overflowing reservation and an overwrite after deliberately bypassing reservation. No supported operation has demonstrated an overwrite. The planner took the [preflight arithmetic correction](epic-1/sprints/s25d.md#q84-reservation-arithmetic) on 13 December 2026. The owner accepted the Q83 failure boundary. |
| **Answered** | The planner took bounded arithmetic and preflight refusal on 13 December 2026. A broken reservation must never overwrite a live slot. [S25D](epic-1/sprints/s25d.md#failure-boundary-for-q83-and-q84) contains a failure after a pointer changes. See the [arithmetic checks](epic-1/sprints/s25d.md#q84-verification), [independent verification](epic-1/sprints/s25d.md#independent-and-coordinator-verification) and [ARM64 write comparison](epic-1/sprints/s25d.md#write-results-for-the-complete-change). |

### Q81. A child's charge at rest 224 bytes lower after it resumed, once on the windows check

| | |
| --- | --- |
| **Found** | 5 December 2026, the windows check of the pull request of Epic 1, sprint S25F, at `43a0fa33` |
| **Question** | `ChildReusableCapacityTests.A_ready_child_resumes_after_maintenance_makes_its_required_capacity_available(limit: RootSlots, returnsSegment: False)` failed once in Release on the GitHub windows runner, under ordinary load. After the child resumed, `HeldInventory.ExpectAtRest` found 4,905,008 bytes charged, where the test expects the 4,905,232 charged before the pause: 224 bytes less. Both states held the identity of a state at rest, the inventory plus the headroom equal to the charge. The same engine code passed the windows check one commit earlier, and build and arm64 passed at both commits. What does the child hold before its pause that it no longer holds after it resumes? Is the test's equality the rule, or may that part change at rest? |
| **Answer** | The coordinator, 5 December 2026, with the cause proven against a fixed seed; the planner approved the fix. The premise of the test was wrong, and the engine behaved as designed. S25F did not cause it: `main` before the sprint failed the same way, 3 of 247 runs on the workstation. A child draws the seed of its hashes at every open. For some seeds, 8 of 480 tried, its load grows the overflow pages of its primary index, and the array of pages they replace waits for the reads in the store of the budget. Background maintenance is off in the test, and no later publication ran a look of the retirement, so the array still waited at the first inventory at rest. A look while the child resumed released it and let the empty store go. The 224 B were that array, an `OverflowPage[1]`, and the store's ring of four places. A case with such a seed failed every time. Once, in about 170 runs, the one key more that the child applies grew the overflow pages itself, and the second inventory was 4,416 B higher. |
| **What the code does** | The test drains the child's retirement before each inventory at rest. Its case of root slots compares the charge without the arrays of the primary index, which one key more may grow, and every other charge to the byte. A case with a seed whose load grows the overflow pages is in the test; it failed before the fix and passes after it, and 200 runs of the test passed. |

### Q72. Index leaves left half full by interleaved ascending runs and by churn

| | |
| --- | --- |
| **Found** | 4 December 2026, the cause of the figures of G1, Epic 1, sprint S25 |
| **Question** | On the reference fixture, the leaves of two secondary indexes are 45% to 47% full after load: User.ByRegionAndLogin and Setting.BySectionAndName. Their keys arrive as 16 ascending runs side by side. A full leaf splits in the middle of its bytes, and only the tree's last leaf is biased toward full ([ordered index](../design/ordered-index.md), "Writes"). The index nodes take 15.07 MB and hold 9.41 MB of entries. The churn trace ends at the loaded logical state, yet it adds 6,550 nodes of 1 KiB, 6.7 MB. Its keys `x~moved` sort beside `x` and split every leaf of ByLogin, ByEmail, Group.ByName and Role.ByName. The leaves come back about half full, above the quarter at which a leaf merges, so they never merge. This is plain waste that costs no read speed to remove. Which rules fill these leaves and keep the reservation of nodes provable? |
| **Answer** | The owner chose the split rule alone on 5 December 2026, and S25F built it. A full leaf that is not the last of its level, and that an ascending run has continued at least *T* times in a row, splits at the insert point in place of the middle of its bytes, so a run that ends anywhere in the tree leaves full leaves, as the last leaf already did. *T* is the leaf credit `c`, and at least 4. The bound of the reservation of nodes is proven again with the run lengths ([ordered index](../design/ordered-index.md), "Writes" and "The reservation"). On the reference fixture the six secondary indexes are at least 90% full after load, User.ByRegionAndLogin and Setting.BySectionAndName from 50% and 53%. Their nodes fall from 14,714 to 10,853, and the retained total after load falls by 4.2 MB, 7.7%. Group.ByName keeps its size through the write trace. The leaves the churn trace splits stay about half full, by the owner's choice; whether compaction moves index nodes is decided in [S41](epic-3/sprints/s41.md) beside Q71. The figures are in the [record of S25F](epic-1/sprints/s25f.md#record). |
| **What the code does** | The header of a leaf holds the place of its last insert and the length of the run (`Storage/Ordered/NodeHeader.cs`). An insert right after the one before continues the run, an insert elsewhere starts it again, and a remove, a rewrite or a merge clears the record (`Engine/Indexes/OrderedTree.cs`). A full leaf whose run length has reached `NodePool.RunThreshold` splits at the insert point (`RunSplitOf`). The last leaf, which the writer's descent recognises on its way down, keeps its own rule, and every other split stays in the middle (`SplitOf`). A split at the insert point between two keys gives its separator the edge identity below every one (`SeparatorOf`), and only a search key of every part meets that identity as equal (`IndexOrder.Compare`), so that a search from the start of the key the split placed first in a leaf reaches it in one descent. `NodePool.Added` and `Removed` count the run length in the progress of a leaf, and the leaf term of `NodePool.Bounds` is the one of the new proof. The tests are under `Engine.Tests/Engine/Indexes/Splits`, with `SearchAtAKeyBoundaryTests`, `Unique/OwnerAcrossARunSplitTests` and the run cases of `Reservation/LevelBoundTests` and `TightLevelBoundTests`. |

### Q75. A child's connection ended while it sent its own batch, once on the arm64 check

| | |
| --- | --- |
| **Found** | 5 December 2026, the arm64 check of a documents-only pull request on `main` at `13386cf5`, at the start of S25R of Epic 1 |
| **Question** | `ChildBatchChargeTests.A_batch_committed_on_a_child_returns_its_charge_at_the_reply_and_the_child_applies_it_within_its_limit` failed once in Release on the GitHub arm64 runner, under ordinary load. The child's commit of its own batch (`Engine.Tests/Engine/Budgeting/Child/ChildBatchChargeTests.cs:64`) threw `LatticeException` from `Forwarder.ForwardAsync`: the connection of the child to its master ended before the child had sent the whole write. The build and windows checks of the same commit passed, and so did all three when the same documents were checked again on `525de4e2`. The child runs at a memory limit only a little above what it needs to apply the batch. Why did the connection end: did the child's budget refuse something on its connection, did the master close it, or something else? |
| **Answer** | The coordinator, 5 December 2026, with the cause proven against a control; the planner set the rule and chose the form of the master's side. The child's own budget refused something on its connection; the master did not close it. A child's outgoing buffer was sized for one frame. Before a send its sender adds an Applied frame and then a full request frame, so the buffer had to grow, and at a limit just above what the child needs the budget refused the growth, which ended the connection. A delay before the send reproduced it every time. The master's delivery to a child had the same defect: its buffer grew whenever a delivery held more than one frame. The rule for both sides: after a connection is accepted, its outgoing buffer never grows, and a full budget never ends a live child's connection. Of the two forms for the master, sending what waits before a frame that would not fit was taken over a buffer sized once for a whole delivery, which would cost 64 KiB more per child; the cost to the master's batching of deliveries is measured in the run of S25F, and the other form is taken if that line falls. |
| **What the code does** | Since the fix on `fix/q75-child-send-buffer`: a connection's outgoing buffer is charged once, when the connection opens, at the size of an Applied frame and a full frame together (`Protocol.AppliedAndMaxFrame`), and it never grows (`Replication/FixedByteWriter.cs`): a frame that does not fit beside what waits is refused before anything is written and charges nothing (`Replication/FrameConnection.cs`). The child's sender takes nothing from the budget for a send (`Engine/Child/Forwarding/ChildSender.cs`). The master sends what waits before every frame of a delivery, a reply, a result or Closed that would not fit (`Engine/Children/ChildConnection.cs`, `MakeRoomAsync`), and the transfer of the schema does the same between its frames (`Replication/Load/SchemaTransfer.cs`). The tests: `FrameConnectionTests` for the child's buffer and the refused frame, and `FullBudgetDeliveryTests`, in which a master whose budget is full keeps a child whose delivery needs more than one frame. One existing test, `CompoundRelocationTests`, sized the connection buffers it expects with the new constant, and no assertion changed. |

### Q74. The payload of the framer of a load is not charged

| | |
| --- | --- |
| **Found** | 5 December 2026, the independent review of the fix of Q73, Epic 1, after S25 |
| **Question** | `RootFramer._payload` (`Replication/Load/RootFramer.cs:29`) is a managed array of `Protocol.MaxDataPayload` bytes, 65,560 B as the budget sizes an array, made for every load a master sends. It is neither charged nor reported. [The memory budget](../design/storage-and-maintenance.md#the-memory-budget) lists the buffers of a load in transfer among the managed structures that are charged. The balance at rest holds, since the array is left out of both the charge and the inventory, but the code and the design document disagree. Is the payload charged and reported like the other buffers of a load, or does the document name it as not charged, with the reason? |
| **Answer** | The planner, 5 December 2026: the payload is charged and reported like the other buffers of a load, and the design document stays as it is. |
| **What the code does** | Since the fix on `fix/q74-load-framer-charge`, and since S33 as part of the bytes a load reserves when its turn comes: a framer takes a payload its caller has reserved and releases the charge when it is disposed (`Replication/Load/RootFramer.cs`). The master's connection disposes it with the copy buffer after the last frame of roots is flushed and before LoadEnd is sent, and on every failure (`Engine/Children/ChildConnection.cs`, `LoadAsync`). While it lives, the payload is reported under the owner `RootFramer`, which the memory gate counts as control and gate metadata (`EngineFootprint`). A load whose bytes the budget cannot hold waits for memory with its turn, as [S33](epic-1/sprints/s33.md) states. One existing test, `CompoundCollectionRelocationTests`, had set its limit without room for the payload; the limit now includes it, and no assertion changed. |

### Q73. Memory held at rest after a refused forwarded batch, once on the windows check

| | |
| --- | --- |
| **Found** | 4 December 2026, the windows check of a documents-only pull request on `main` at `6db077e6`, after S25 of Epic 1 |
| **Question** | `RootSlotBudgetTests.A_resource_refused_forwarded_batch_names_no_member_and_leaves_values_revisions_and_positions_unchanged(limit: RootSlots)` failed once in Release on the GitHub windows runner, under ordinary load. `HeldInventory.ExpectAtRest` expected 4,965,200 bytes at rest and found 5,030,816, which is 65,616 more: 64 KiB and 80 B. The build and arm64 checks of the same commit passed, and so did all three when S25 merged. What does the engine hold at rest that the inventory does not expect, and when is it released? |
| **Answer** | The coordinator, 5 December 2026, with the cause proven against a control; the owner approved the fix. The 65,616 B are the buffer through which the master copies the roots of a child's load: one piece of 64 KiB, 65,560 B, and its list of pieces at capacity 4, 56 B. The master's connection stopped reporting the buffer before it sent LoadEnd, and released its charge only when the send of LoadEnd had completed. A child whose catch-up is empty is Ready as soon as it has LoadEnd, so the inspection of the master right after the child opened could fall between the two. A delay after the send of LoadEnd reproduced it: the RootSlots case failed by exactly 65,616 B, and the Memory case by its grown buffer. It was an order of the engine's report, not memory kept: the charge was right, and the buffer was released a moment later. |
| **What the code does** | Since the fix on `fix/q73-load-buffer-release`: the master releases the buffer, and stops reporting it, after the last frame of roots is flushed and before LoadEnd is sent (`Engine/Children/ChildConnection.cs`, `LoadAsync`). Against the same delay both cases pass. No test changed. |

### Q70. A delete refused for memory when the budget is nearly full

| | |
| --- | --- |
| **Found** | 4 December 2026, the investigation of an intermittent test, Epic 1, sprint S25 |
| **Question** | Every ordinary write reserves its estimate before anything else, a delete too: `PerUnitBytes` and `PerMemberBytes`, 3,328 B for one (`Engine/Writes/WriteCoordinator.cs:810`, `:842`). With less free room than that, a delete is refused with `WriteRejected` and `Memory` after the resolution of Q14, also the delete of a present key that would free memory, and the message names the entity as if it had to be held. Reproduced with 3,320 B free, for an absent and for a present key; with 3,328 B free the delete commits. Can an application still delete when the budget is full, and which reading of O20 decides it? |
| **Answer** | The owner, 4 December 2026, on the planner's proposal (option A, in S25): a single delete, one entity in one call, is never refused for memory. When ordinary admission refuses it after the resolution of Q14, it takes a reserve the engine keeps for one delete, and while another delete holds it, it waits, bounded and cancellable. The reserve is a part of the headroom computed from the schema: the estimate of one delete of the largest entity type, its index nodes in every index and the growth of the retired list, measured like the other parts. It is whole again once what the delete freed is released after the reads. An insert or an update never takes it, a batch of deletes follows ordinary admission, and a delete of an absent key is a result. A refusal that remains names what was refused; that part is the planner's, whatever the answer. What a delete frees is not bytes of the budget: the slots it frees are reused by later writes of their size class, and the budget gets bytes back only when maintenance empties a segment beyond the one it keeps (automatic incremental compaction), so an insert refused at a full budget can still be refused right after deletes, until compaction has emptied a segment; whether it should wait for that is Q71. Bounded by the owner, 16 December 2026, "up to one frame": on a child and for a delete a child forwards, the guarantee covers a delete whose request fits one frame, about 64 KB; a longer one is refused with `WriteRejected` and `Memory` on a full child, saying that its request takes more than one frame, and on a full master it waits as a piece and ends `Unavailable` at its deadline |
| **What the code does** | Since S25 a single delete on the master takes the reserve; since S33 a delete a child forwards gets the same outcome on the master, and a child keeps a reserve of its own for a delete of one frame |
| **Where the rule lives** | [Write admission](../decisions/write-admission.md), the amendment of 4 December 2026, and the record of [S25](epic-1/sprints/s25.md); a delete a child forwards gets the same outcome on the master with [S33](epic-1/sprints/s33.md) |

### Q67. A forwarded request refused for memory before the resolution

| | |
| --- | --- |
| **Found** | 27 November 2026, review of the estimates of the write units, Epic 1, sprint S24B |
| **Question** | A write a child forwards is refused on the master, before it is admitted, at three places: when a piece of its body cannot be held in the connection's buffers, when its estimate is reserved as the master starts to handle the request — `PerUnitBytes` and `PerMemberBytes` for each member, 3,328 B for one — and when the import grows to check its root. Each refusal is replied at once with `WriteRejected` and `Memory`, without the resolution of Q14 (free what is retired, wait for the reads that hold it, try once more alone), which the same write submitted on the master goes through. Should the refusals of the receiver go through the resolution? |
| **Answer** | Taken by the planner, 30 November 2026, for the owner to read: yes. A write a child forwards is a write of the master, and an application meets it through the same interface as a write submitted there (principle 4). By O20, read with Q14 as amended on 16 November 2026, a write is refused only when it does not fit beside the stored data. Its estimate and the growth of its root check go through the resolution a write submitted on the master goes through, bounded as that wait is. A piece its connection's buffers cannot hold slows the reading of that connection instead of refusing the request, and is refused only when it cannot fit beside the stored data. The wait does not run in the loop that receives the child's requests: handled there, a refusal ended the child's connection in S24B, and that one connection carries every request of the child |
| **What the code does** | Since S33: the receiver computes the estimate and reserves nothing; the write path reserves it at the first try, and a refusal goes through the resolution, never on the receiving task. The master holds the import of its root check from open. A piece the budget refuses pauses the reading of its connection. Each wait ends at half of the time the call had left with `Unavailable`, not executed (`ForwardedEstimateTests`, `RootCheckTests`, `PieceWaitTests`, `TimeLeftTests`) |
| **Where the rule lives** | The [engine contract](../design/milestone-1-engine-contract.md), the requests of a child on the master, and the owner's decision on [the time a forwarded write has left](epic-1/decisions.md) |

### Q68. A growth refused while a child loads, before the drain

| | |
| --- | --- |
| **Found** | 29 November 2026, the architect's review after S24B, Epic 1 |
| **Question** | Before Ready, `ReceivedChanges.Place` tries a root the arena refused once more after a drain. A growth that the budget refuses inside the same preparation — the child's key set, the list of prepared roots, a page of the root table (`Child/Loading/ReceivedChanges.cs:623,646,654`) — throws `BudgetRefusedException`, and the open ends at once with `Unavailable` (`Child/Loading/ChildLoad.cs:54`), without the drain that could release replaced directories and empty segments. After Ready, `ApplyAttempt` treats both refusals alike. Should `Place` drain and try again after a refused growth as well? |
| **Answer** | Taken by the planner, 30 November 2026, for the owner to read: yes. A refusal by memory on a child has one resolution in both phases of its life. A growth the budget refuses while the child loads drains and is tried once more, as a root the arena refuses already is, and as both are after Ready. Q14 keeps maintenance and safe reclamation running while application waits for capacity, and principle 9 asks the database to wait where it can instead of refusing. If the second try is refused too, the open ends with `Unavailable` as now: a load never exposes incomplete data, and a refusal by capacity starts no loop of reloads. Added by the planner, 25 December 2026: a child that loads again in place gives back all memory of a load refused so and tries the whole load once more; refused there too, it is Faulted for `Memory` |
| **What the code does** | Until S34, as at `7127e778`: the refused growth ends the open at once with `Unavailable` |
| **Where the rule lives** | The brief of [S34](epic-1/sprints/s34.md), which owns the load and the reload of a child |

### Q69. What the counter of the text table reports

| | |
| --- | --- |
| **Found** | 29 November 2026, the architect's review after S24B, Epic 1 |
| **Question** | The text table is still sized by the per-class field formulas of S24: 29 uses of `FieldBytes` and `ObjectBytes` in `Storage/Text`, for example `TextTable.cs:36,40`, `TextLocator.cs:27-38` and `TextPages.cs:24-29`. They feed `EngineCounters.TextTableBytes` and `TextTable.MeasureCapacity`, which the tests of the text metadata read, beside the charge of the same arrays by structure and their `ReportHeld`. Should the counter report what is charged, and the formulas and the measurement-only members of the text table go? That changes the counter and assertions of those tests. `TextLocator.HeldByOneRead`, which the headroom uses, stays either way |
| **Answer** | Taken by the planner, 30 November 2026, for the owner to read: yes. Since S24B, the owner's decision of 27 November 2026, memory is charged by structure, and the engine keeps one model of what it holds. The counter of the text table reports what the budget charges for the text table. The per-class field formulas of `Storage/Text` and the members of the text table that only measurements read go, and what read them reads the counter. `TextLocator.HeldByOneRead`, which the headroom uses, stays. The assertions of the text metadata tests on the counter change with it, tests first. This comes before the gate of S25, which counts the text tables on the side of the engine. Amended by the planner on 4 December 2026: the S25 breaker showed that a read can hold a chain of dropped branches, so HeldByOneRead and its reserve go; replaced text leaves and dropped branches are released after reads, as replaced directories are. |
| **What the code does** | Since S25: the counter reports the charge by structure (`d598a959`), and replaced text leaves and dropped branches of the locator are released after the reads (`074b2e70`) |
| **Where the rule lives** | The brief of [S25](epic-1/sprints/s25.md) |

### Q54. What the binding of an index value does where the documents do not say

| | |
| --- | --- |
| **Found** | 21 November 2026, the coordinator's inventory for Epic 1, sprint S15, part 2 |
| **Question** | Three points that neither the engine contract nor Q07.3.6 decides. (1) Is a .NET enum value accepted for an Enum part? (2) Is an integer the enum type does not declare refused as a bound of a range as well as an exact value? (3) Is a null given as `string` a null with a type? |
| **Answer** | Taken by the planner, 21 November 2026, for the owner to read at the close of the sprint. (1) No: an Enum part is given as its integer; accepting the .NET enum would need a rule of agreement at every search and can be added later. (2) Yes: the contract rejects invalid enum and Flags bits for "lookup/bound parameters" alike. (3) Yes: Q07.3.6 checks a null by its declared type, and `string` is one; a null given as `object` has none. Taken by the coordinator, 21 November 2026, after the review of the sprint, from the same rule: a null given as any other class has a type no scalar field has and is refused for every part, as a `Nullable` without a value of such a type is |
| **What the code does** | As the brief of S15, part 2 says, and a null given as a reference type other than `string` and `object` is refused for every part. The [enum and bounds tests](../../src/Moltaro.Lattice.Tests/Indexes/ValueBinding/EnumAndFlagsTests.cs) and [typed null tests](../../src/Moltaro.Lattice.Tests/Indexes/ValueBinding/TypedNullTests.cs) verify the rule. |
| **Where the rule lives** | The brief of S15, part 2 in the [document of Epic 1](epic-1/README.md) |

### Q61. Does "stable write inputs" allow a batch and an update to take their input when it is added?

| | |
| --- | --- |
| **Found** | 23 November 2026, the document review of the contract of stage 5, part 2 |
| **Question** | `docs/decisions/mutation-commands.md`, "Stable write inputs until completion", tells a caller to keep the input of an asynchronous write unchanged until it completes and says the public contract "does not expose early release in v1". A write batch takes each member as it is when it is added (`WriteBatchTests.Batch_saves_the_entity_as_it_was_when_added`, since the contract stage), and an update of S20 takes each value the same way. Is that a release the record did not want to promise? |
| **Answer** | Taken by the planner, 23 November 2026, for the owner to read: no. The record speaks of the input of an asynchronous write between its start and its completion; adding to a batch or to an update is synchronous and starts no write, and what was added is the batch's own from then on. A write of a set, `SaveAsync` and the others, keeps the rule of the record |
| **What the code does** | A member of a batch is encoded when it is added (S17). The [batch tests](../../src/Moltaro.Lattice.Tests/ReadsAndWrites/Batches/WriteBatchTests.cs) and [update submission tests](../../src/Moltaro.Lattice.Tests/ReadsAndWrites/PartialUpdates/UpdateSubmissionTests.cs) check that later edits to the supplied values do not change the captured operands. |
| **Where the rule lives** | The remarks of `ILatticeWriteBatch`; the brief of S20 in the document of Epic 1 |

### Q62. Two rules of the schema language that the stored form of S18 brings

| | |
| --- | --- |
| **Found** | 24 November 2026, the study of Epic 1, sprint S18 |
| **Question** | An owned value is stored inside its holder, so the fixed part of an entity can outgrow one block through its owned types; and the record of an element of a List has to fit one chunk. Until now the contract stated a size rule only in a clause of `LatticeIndex`. May a schema be refused for either? |
| **Answer** | Taken by the planner, 24 November 2026, for the owner to read: yes, both are rules of the schema language, the same in every process, checked when a database compiles its layouts at its open (`InvalidSchema`, the entity type named) and stated in the remarks of `LatticeEntityType` and `LatticeOwnedType`; every node compiles them by the same code, so a schema means the same on every node; a schema would need thousands of fixed fields to meet them |
| **What the code does** | The [open tests](../../src/Moltaro.Lattice.Tests/NestedValues/Bounds/SchemaRuleTests.cs) open at the limit and report `InvalidSchema` for an oversized fixed root or List element. |
| **Where the rule lives** | The brief of S18 in the [document of Epic 1](epic-1/README.md); the remarks named above |

### Q66. May segment evacuation start without a sparse occupied region?

| | |
| --- | --- |
| **Found** | 25 November 2026, the study of Epic 1, sprint S23 |
| **Question** | The S23 acceptance starts a compaction pass on an occupied region below half live occupancy. A 64 KiB region has one slot for the 64 KiB class and two for the 32 KiB class. A live block can therefore keep an otherwise empty segment from being released even when another segment has a compatible destination. May a separate segment evacuation start in this case, with the same bounded steps, headroom and reserve? |
| **Answer** | The owner, 26 November 2026. Q66 decided S23's scope. S23 shipped the below-half region trigger. S23A implements the separate segment trigger, using existing compatible space outside the source and preserving bounded work, reader protection, relocation headroom and the standing reserve. |
| **Evidence** | In the isolated allocator probe, the strict trigger selected neither source. With an outside destination, one physical move returned 4,194,304 bytes to the native allocator and left the original 4,194,304-byte reserve in place. Without a destination the probe attempted no allocation and returned no bytes. See the [probe recipe](epic-1/sprints/s23.md#q66-segment-evacuation-probe). |
| **Implementation and verification** | [Segment selection in the arena](../../src/Moltaro.Lattice.Engine/Storage/Arena.cs#L309), the [S23A contract and implementation record](epic-1/sprints/s23a.md#s23a--evacuate-nearly-empty-segments), and its [ARM64 verification](epic-1/sprints/s23a.md#s23a-arm64-verification). [S23 closure](epic-1/sprints/s23.md#s23-closure) records the earlier scope decision. |

### Q64. When does an update validate its copied content?

| | |
| --- | --- |
| **Found** | 24 November 2026, the study of S20 |
| **Question** | The public contract separates errors of command shape from validation of copied data. When is the latter checked if the builder is submitted as a member of a batch, and who owns the update after that call refuses it? |
| **Answer** | Taken by the planner, 24 November 2026. A separate `CommitAsync` consumes a valid nonempty submission and reports `ValidationFailed` through the returned task before database state or write conditions are checked. `batch.Update` validates the copied content synchronously, as other members do. It consumes the update only when the add succeeds. Both builders are unchanged by a refusal. The [S20 internal contract](epic-1/sprints/s20.md#internal-contract-of-s20) specifies the order of competing failures. |

### Q1. A .NET enum that does not agree with the enum type of the schema

| | |
| --- | --- |
| **Found** | 14 November 2026, tests of Epic 1, sprint S02 |
| **Question** | The brief of S02 lets a class declare a property as a .NET enum and gives one rule, for two names of one value. It does not say what happens when the .NET enum has a name or a value the schema does not declare, or lacks one the schema declares |
| **Answer** | The owner, 14 November 2026: it is handled exactly as a schema that does not match. The binding is refused, as it is for a class that does not agree with its entity type; nothing is guessed, mapped or tolerated |
| **Where the rule lives** | Decision O15 and the brief of S02 in the [document of Epic 1](epic-1/README.md) |

### Q5. Does a layout fingerprint cover the identity of its entity type and its primary key?

| | |
| --- | --- |
| **Found** | 14 November 2026, tests of Epic 1, sprint S02 |
| **Question** | The brief of S02 lists what the layout fingerprint of an entity type covers — the string encoding and, for every field, identity, type, nullability, string storage and the underlying type of an enum — and what it does not. The identity of the entity type and its primary key are in neither list |
| **Answer** | The owner, 14 November 2026, through the planner's session: the primary key is covered, the identity of the entity type is not. Which field is the key decides how an entity is found in the saved base, so a change of the key field has to be seen by a migration; the fingerprints of one entity type are compared across two versions of a schema, where its identity is the same, so two entity types with the same fields and key have the same layout fingerprint. The fingerprint of the schema does not change: it covers both already |
| **Where the rule lives** | The brief of S03 in the [document of Epic 1](epic-1/README.md), which extends the layout fingerprint anyway. S02 delivers the fingerprint without the key, as its brief lists it; the recorded layout value changes in S03; the recorded value of the schema fingerprint is recorded again there only if the extension of S03 changes it |

### Q7. Is a policy on a field of the wrong type an error of the descriptor?

| | |
| --- | --- |
| **Found** | 14 November 2026, tests of Epic 1, sprint S02 |
| **Question** | The approved choice "the descriptor is closed" refuses a property the reader does not know. It does not speak of a property the reader knows in the wrong place: `Comparison` or `StringStorage` on a field that is not a String, `Enum` on a field that is not of type Enum |
| **Answer** | The owner, 14 November 2026: yes. Each is `InvalidSchema` with the field named; a misplaced policy is never ignored |
| **Where the rule lives** | "Choices made in the contracts of S02 to S12" and the brief of S02 in the [document of Epic 1](epic-1/README.md) |

### Q12. The documentation of unique indexes states the intended behavior as present

| | |
| --- | --- |
| **Found** | 14 November 2026, review of Epic 1, sprint S02 |
| **Question** | `LatticeIndex.IsUnique`, `LatticeErrorEnum.UniqueConstraintViolation` and the remarks of `ILatticeSet<TEntity>` describe a unique index as enforced. Until S16 every write of an entity type that declares one is refused with `NotSupportedException`, and no XML text said so; `ILatticeIndex` does say "Not implemented yet" for search |
| **Answer** | The owner, 14 November 2026, through the planner's session and then directly: yes, the sentence is added, and in the branch of S02 instead of a change of its own |
| **Where the rule lives** | The XML documentation of the three members, since S02. S16 removed the sentences when it implemented unique indexes (2da3bf7): remark 8 for the coordinator in the [document of Epic 1](epic-1/README.md) |

### Q8. Is a property given twice an error of the descriptor?

| | |
| --- | --- |
| **Found** | 14 November 2026, implementation of Epic 1, sprint S02 |
| **Question** | JSON lets an object name a property twice, and a reader then takes one of the two values silently. Neither the brief nor a decision says what the schema reader does |
| **Answer** | The owner, 14 November 2026: yes. It is `InvalidSchema` with the property named, at every level of the descriptor |
| **Where the rule lives** | "Choices made in the contracts of S02 to S12" and the brief of S02 in the [document of Epic 1](epic-1/README.md) |

### Q13. Where does a saved compiled schema end?

| | |
| --- | --- |
| **Found** | 14 November 2026, review of Epic 1, sprint S02 |
| **Question** | The fix that made the reader of a saved schema strict also decided two things nobody had asked for. `LatticeSchema.Load(path)` refuses a file that has data after the schema; before, such a file loaded. `LatticeSchema.Load(stream)` reads one schema and leaves the stream right after it, so the same bytes load through a stream. Are these the rules? |
| **Answer** | The owner, 14 November 2026: yes, a file with data after the schema is refused. Data after a schema in its own file means damage or two files joined, and it is not passed off as a success. A stream is the caller's: one schema is read from it and what follows is left to the caller |
| **Where the rule lives** | The documentation of `LatticeSchema.Load(string)` and `LatticeSchema.Load(Stream)`, the tests of `DamagedCompiledSchemaTests`, and the brief of S02 in the [document of Epic 1](epic-1/README.md) |

### Q9. May an enum type declare no members?

| | |
| --- | --- |
| **Found** | 14 November 2026, review of Epic 1, sprint S02 |
| **Question** | An enum type with `"Members": []` compiles. An ordinary enum type without members has no valid value, so a field of it that is not nullable can never be written; a Flags type without members accepts zero only. Q03.5 and the brief say nothing |
| **Answer** | The owner, 14 November 2026, through the planner's session: no. An enum type declares at least one member, a Flags type like an ordinary one; `"Members": []` is `InvalidSchema` with the enum type named. A Flags type whose only member is zero stays valid. The check is made in S03; S02 delivers enum types as its brief has them, and an empty list compiles until then |
| **Where the rule lives** | The brief of S03 in the [document of Epic 1](epic-1/README.md) |

### Q10. Which catalog versions are valid?

| | |
| --- | --- |
| **Found** | 14 November 2026, review of Epic 1, sprint S02 |
| **Question** | `"SchemaVersion": 0` and a negative one compile, as they did before S02. Since S02 the number is the catalog version, which the milestone contract calls monotonically increasing; nothing says where it starts or what a descriptor without it means |
| **Answer** | The owner, 14 November 2026, through the planner's session: a catalog version is a whole number from 1; zero or below is `InvalidSchema` with the property named. A descriptor without `SchemaVersion` has version 1, as before, and the property stays optional. "Monotonically increasing" means that the target schema of a migration has a greater version than the stored one |
| **Where the rule lives** | The range and the default: the brief of S03 in the [document of Epic 1](epic-1/README.md), which makes the check and words the documentation of `LatticeSchema.Version`. The rule that a version grows: the brief of S37 in the same document |

### Q11. Should a saved compiled schema carry a digest of itself?

| | |
| --- | --- |
| **Found** | 14 November 2026, fixes after the review of Epic 1, sprint S02 |
| **Question** | A truncated or malformed saved schema is refused. A byte change that still forms a valid schema — another name, another identity — loads as another schema, because the format carries no checksum. The fingerprint does not cover names, so it does not show such a change either |
| **Answer** | The owner, 14 November 2026, through the planner's session: yes. The binary form of a compiled schema ends with SHA-256 over every byte before it, and a load refuses a difference with `InvalidSchema` before it decodes anything of the body. It comes in S03 with the format version that sprint changes anyway; S02 delivers the form without a digest |
| **Where the rule lives** | The brief of S03 in the [document of Epic 1](epic-1/README.md) |

### Q6. The write batch does not document every way a class can fail to bind

| | |
| --- | --- |
| **Found** | 14 November 2026, implementation of Epic 1, sprint S02 |
| **Question** | The members of `ILatticeWriteBatch` that take an entity class documented `BindingFailed` as "the schema declares no entity type for the class". A batch binds the class as a set does, so a class that lacks a property, or whose .NET enum does not agree with the schema, fails there too |
| **Answer** | The owner, 14 November 2026, through the planner's session: the documentation is completed now, in the branch of S02, because S02 added a cause of `BindingFailed` and the document that owns a behavior is updated in the same change |
| **Where the rule lives** | The XML documentation of `ILatticeWriteBatch`, which points to `ILatticeDatabase.Set<TEntity>()`; that member names every cause, since S02 |

### Q3. Nothing guards the exact pin of the index package

| | |
| --- | --- |
| **Found** | 14 November 2026, review of Epic 1, sprint S01 |
| **Question** | `Arc.Collections` is pinned as `[2.2.0]`, but the test of the engine's dependencies compares the resolved version, so it stays green when the brackets are dropped and the package could then float for a user of the engine package. Should a test hold the exact pin? |
| **Answer** | The owner, 14 November 2026, through the planner's session: yes, a test holds the declaration itself, brackets included. It is added in S04, the first sprint that puts code into the engine |
| **Where the rule lives** | The brief of S04 in the [document of Epic 1](epic-1/README.md) |

### Q2. Is the squash enforced or only agreed?

| | |
| --- | --- |
| **Found** | 14 November 2026, review of the change that lets the coordinator merge |
| **Question** | [Branches and releases](branches.md) says every pull request is squashed, while the ruleset of `main` and the settings of the repository still admitted a merge commit. Should the ruleset allow the squash only? |
| **Answer** | The owner, 14 November 2026, through the planner's session: yes, the squash is enforced. The ruleset file allows the squash only, and the setting of the repository that admits merge commits is switched off |
| **Where the rule lives** | `.github/rulesets/main.json` and [branches and releases](branches.md), since S02. The owner applies the ruleset and the setting on GitHub; until then the coordinator keeps naming the squash explicitly |

### Q4. What does the Identity package validate in the new descriptor form?

| | |
| --- | --- |
| **Found** | 14 November 2026, tests of Epic 1, sprint S02 |
| **Question** | The brief of S02 says the Identity package's "descriptor and its validation follow the new form". It does not say whether the validation of an application's schema also compares the comparison and the string storage of a field, or the identities of the indexes, with what the package needs |
| **Answer** | The owner, 14 November 2026, through the planner's session: the validation compares, for every field of the default declaration, its type, its nullability and its string comparison. It compares neither the string storage nor an identity. The comparison decides which values are equal, so what an index finds and what a unique index refuses, and Identity tells some of its values apart by case; the storage changes memory and the cost of a write only; identities belong to the application's schema, and the stores address everything by name |
| **Where the rule lives** | [The stores of ASP.NET Core Identity](../design/identity-stores.md#the-schema-belongs-to-the-application), "The schema belongs to the application". It is implemented in Epic 2; during Epic 1 the validation keeps comparing type and nullability |

### Q14. A class can fail to bind with an exception that is not a `LatticeException`

| | |
| --- | --- |
| **Found** | 14 November 2026, review of Epic 1, sprint S02 |
| **Question** | Binding a class reports a class that does not agree with its entity type as `BindingFailed`. Two classes escaped that: one with a static property named like a field threw `ArgumentException` from `Set<TEntity>()`, and a derived class that hides a property with one of another type threw `AmbiguousMatchException`; both also from the typed members of a write batch. The code is older than S02. Are both `BindingFailed`, with the property named? |
| **Answer** | The owner, 14 November 2026, through the planner's session: yes. The property of a field is found as C# finds it by that name, on the most derived class that declares one; it has to be an instance property with get and set and of the type the field needs. A hiding property of that type binds; a static property, and a hiding property of another type, are `BindingFailed` with the property named |
| **Where the rule lives** | The brief of S03 in the [document of Epic 1](epic-1/README.md), which fixes it with the binding it extends |

### Q15. What is the element type of a collection of owned values in a bound class?

| | |
| --- | --- |
| **Found** | 14 November 2026, contract of Epic 1, sprint S03 |
| **Question** | The brief of S03 said a List is a `List<T>` where "T is the `ValueType` of the inner declaration", and that `ValueType` of an Owned position is `LatticeOwnedValue`. It also said that in a bound class an owned value is "the class named by `ClrType` of its owned type". For a collection of owned values in a bound class the two sentences gave different T. Which one binds, and what does a class do with an owned type that names no `ClrType`? |
| **Answer** | The planner, 14 November 2026, from the sentence of the brief on a bound class, and reported to the owner: `ValueType` says what a record holds. A bound class holds the same data in its own types, by one rule for every position: an owned value is the class of its owned type as a property, an element or a value. An owned type that names no `ClrType` has no form in a class, and neither has `LatticeOwnedValue`: both are `BindingFailed` |
| **Where the rule lives** | The brief of S03 in the [document of Epic 1](epic-1/README.md): the table "In a bound class" |

### Q16. May an owned type contain itself?

| | |
| --- | --- |
| **Found** | 14 November 2026, contract of Epic 1, sprint S03 |
| **Question** | Nothing said whether an owned type may have a field of its own type, directly or through a List, a Map or another owned type. Q02 excludes cycles of ownership between values; a type that refers to itself through a nullable field or a collection has none in its values, but its layout and both fingerprints would have to describe a type in terms of itself |
| **Answer** | The owner, 14 November 2026, through the planner's session: no. An owned type does not contain itself, directly or through another owned type, a List or a Map; such a declaration is `InvalidSchema` with the owned types on the way named, whether the field is nullable or not. A Reference is not containment. Allowing it would make every walk over values bear any depth and need a depth limit as a setting; the restriction can be lifted later without changing the meaning of a schema that compiles under it |
| **Where the rule lives** | The brief of S03 in the [document of Epic 1](epic-1/README.md) |

### Q17. The scope of an owned type's identity, name and class

| | |
| --- | --- |
| **Found** | 14 November 2026, contract of Epic 1, sprint S03 |
| **Question** | The brief gave an owned type an `Id`, a `Name` and an optional `ClrType` and did not say in which scope each is unique. May an owned type and an entity type have the same identity, the same name, or name the same .NET class? May two owned types name the same class? |
| **Answer** | The planner, 14 November 2026, from the scopes S02 gave enum types and entity types, and reported to the owner: owned types are a scope of their own for identities and for names, so an owned type may have the identity or the name of an entity type or an enum type. A .NET class is named by at most one type of the schema: two owned types, or an owned type and an entity type, that name the same class are `InvalidSchema` |
| **Where the rule lives** | The brief of S03 in the [document of Epic 1](epic-1/README.md) |

### Q18. A null key value for an index part behind an absent owned value

| | |
| --- | --- |
| **Found** | 14 November 2026, contract of Epic 1, sprint S03 |
| **Question** | The check of a search key refuses null for a part whose field is not nullable. By decision P9 a part that is a path through owned values is null when an owned value on the path is absent, even when the indexed field itself is not nullable. Does the check of S03 have to know this, or does it come with S18? |
| **Answer** | The planner, 14 November 2026, from decision P9 and the rule that a check needing no engine works from the start, and reported to the owner: the check of S03 accepts null for a part whose field is nullable or whose path has a nullable owned step, and refuses it for any other part with `ArgumentException`. That the entity is then found by a search for null stays with S18 |
| **Where the rule lives** | The brief of S03 in the [document of Epic 1](epic-1/README.md) |

### Q19. Which fields may be the last step of an index part?

| | |
| --- | --- |
| **Found** | 14 November 2026, tests of Epic 1, sprint S03 |
| **Question** | The brief of S03 accepted an index part "when … the last is a field an index may have", and S02 refuses a Binary field. May a part end at an Owned field, at a Reference, or at a List, a Map or a Set? |
| **Answer** | The planner, 14 November 2026, from Q03.4.2, confirmed by the owner: a part ends at a scalar that is not Binary, an Enum or a Reference, the types that have an equality of their own. A Reference is compared as the key of its target. A part that ends at an Owned field or a collection is `InvalidSchema` |
| **Where the rule lives** | The brief of S03 in the [document of Epic 1](epic-1/README.md) |

### Q20. Is an integer of another width accepted inside a collection of a record?

| | |
| --- | --- |
| **Found** | 14 November 2026, tests of Epic 1, sprint S03 |
| **Question** | A record accepts for an integer field "an integer of another width when it fits". Is a `List<int>` accepted for a List of Int64, and an `int` key for a Map of Int64 keys? The same for an integer inside a `LatticeOwnedValue` |
| **Answer** | The planner, 14 November 2026, from the purpose of the rule, confirmed by the owner: the element, key and value types of a collection are exact, and another one is `ArgumentException`. An integer of another width is accepted only where a value is given by itself: a field of a record, a field of a `LatticeOwnedValue`, a primary key, a part of a search key |
| **Where the rule lives** | The brief of S03 in the [document of Epic 1](epic-1/README.md) |

### Q21. Which comparer has a Map or a Set of references?

| | |
| --- | --- |
| **Found** | 14 November 2026, tests of Epic 1, sprint S03 |
| **Question** | A Reference declaration has no comparison of its own. When the key of its target is a String compared without case, does a Map or a Set of references ignore case as well, and does a fingerprint cover it? |
| **Answer** | The planner, 14 November 2026, from Q03.4.2, confirmed by the owner: a reference compares as the key of its target, comparison included, so such a Map or Set ignores case. No fingerprint gains anything: the layout fingerprint never covers a comparison, and the fingerprint of the schema already covers the comparison of the target's key and the identity of the target |
| **Where the rule lives** | The brief of S03 in the [document of Epic 1](epic-1/README.md); the consequence for a migration in the brief of S37 |

### Q23. Which error comes first for an object with an invalid nested value?

| | |
| --- | --- |
| **Found** | 14 November 2026, tests of Epic 1, sprint S03 |
| **Question** | Until S18 and S19 a write of an entity type with one of the new fields is refused with `NotSupportedException`. Through a set, does an invalid object or record get `ValidationFailed` or that refusal? |
| **Answer** | The planner, 14 November 2026, from the rule that a check needing no engine works from the start, confirmed by the owner: validation comes first, through a set as through a write batch. An invalid value at any depth is `ValidationFailed`, and only a valid object or record ends in `NotSupportedException` |
| **Where the rule lives** | The brief of S03 in the [document of Epic 1](epic-1/README.md) |

### Q24. Forms of the descriptor that the brief of S03 does not mention

| | |
| --- | --- |
| **Found** | 14 November 2026, tests of Epic 1, sprint S03 |
| **Question** | An index part written as a path of one identity, `[[2]]`; an empty path; the same part twice in one index; an owned type without fields; an empty `ClrType` on an owned type; and the sentence on Map keys and Set elements, which could be read as excluding Enum and Reference |
| **Answer** | The planner, 14 November 2026, from what S02 does for the same things one level up and the owner's answer to Q9, confirmed by the owner: `[[2]]` and `[2]` are the same part; an empty path and the same part twice are `InvalidSchema`; an owned type declares at least one field, and its `ClrType` is not empty when given; a Map key and a Set element are a scalar that is not Binary, an Enum, or a Reference |
| **Where the rule lives** | The brief of S03 in the [document of Epic 1](epic-1/README.md) |

### Q25. Does validation also come before the refusals of S02?

| | |
| --- | --- |
| **Found** | 14 November 2026, documentation of Epic 1, sprint S03 |
| **Question** | By the answer to Q23 an invalid object or record of an entity type with an owned value, a collection or a reference is `ValidationFailed`, and only a valid one ends in `NotSupportedException`. Is the same true of what S02 has the placeholder refuse: a unique index, a comparison that ignores case, Dictionary storage, an enum field, a schema in UTF-16? |
| **Answer** | The planner, 14 November 2026, from what the code already does: yes, for every entity type. A write first checks its arguments and validates the entity against the schema, and only a write that passes ends in `NotSupportedException`. A check that belongs to what is not implemented is not made: whether an integer is a declared value of its enum type, and whether a unique index already holds the key |
| **Where the rule lives** | The brief of S03 in the [document of Epic 1](epic-1/README.md), with the sentence for the "Not implemented yet" parts of the public documentation |

### Q22. Does a record hold an owned value it is given, or a copy of it?

| | |
| --- | --- |
| **Found** | 14 November 2026, tests of Epic 1, sprint S03 |
| **Question** | The brief said the input of a List, a Map or a Set is copied. It did not say whether collections inside it are copied too, or whether a `LatticeOwnedValue` or a byte array that is set into a record is held as the same object or copied. The question was put on this code: `home["City"] = "Kyiv"; record["Home"] = home; home["City"] = "Lviv";` and then a write |
| **Answer** | The owner, 14 November 2026, through the planner's session: copied; Kyiv is written. A record copies every value that is set into it, at every depth, owned values and byte arrays included, and holds nothing of the caller's. What a record returns is its own and the same object every time, and a value inside a record is edited through what the record returns. Not chosen: a record that holds an owned value and a byte array as given, and a switch that leaves the choice to the caller. A bound class is not touched: its object holds what the application assigns, and the write copies it |
| **Where the rule lives** | The brief of S03 in the [document of Epic 1](epic-1/README.md); what a write and a read copy is asserted in S18, whose brief has the sentence |

### Q26. Does an owned value return its own values, as a record does?

| | |
| --- | --- |
| **Found** | 14 November 2026, tests of Epic 1, sprint S03 |
| **Question** | By the answer to Q22 what a record returns is its own and the same object every time. The brief did not say what a `LatticeOwnedValue` returns, nor what happens to an owned value that was made invalid through a collection it returned |
| **Answer** | The planner, 14 November 2026, as a consequence of the owner's answer to Q22, confirmed by the owner: a `LatticeOwnedValue` returns as a record does, its own collection, owned value or byte array, the same object every time. An owned value made invalid through a collection it returned is refused with `ArgumentException` and the field named when it is set into a record, into another owned value or into a collection, because setting it copies and checks what it holds |
| **Where the rule lives** | The brief of S03 in the [document of Epic 1](epic-1/README.md) |

### Q27. The schema names a type of the access layer

| | |
| --- | --- |
| **Found** | 14 November 2026, implementation of Epic 1, sprint S03 |
| **Question** | The brief of S03 puts `LatticeOwnedValue` into `Moltaro.Lattice.Access` and has `LatticeValueDeclaration.ValueType` of an Owned position report it. So a type of `Schema` names a type of `Access`, while `Access` is built on `Schema`, which principle 11 of `AGENTS.md` does not allow. Does `LatticeOwnedValue` belong to the namespace of the schema, or is this one reference an exception to record? |
| **Answer** | The owner, 14 November 2026, through the planner's session: the one reference stays and is recorded as an exception; no code and no contract changes. Not chosen: moving `LatticeOwnedValue` into the schema namespace, and taking `ValueType` out of the schema |
| **Where the rule lives** | Exception X5 in the [exceptions to the rules](exceptions.md) |

### Q28. Limits that the implementation of S03 set by itself

| | |
| --- | --- |
| **Found** | 14 November 2026, implementation of Epic 1, sprint S03 |
| **Question** | Three bounds were in the code and in no brief: declarations nested at most 64 deep, a saved form whose body is longer than an array can hold refused as damage, and no bound on a chain of owned types that each hold the next, where the walk over a value and the binding of a class recurse as deep as the chain. Principle 9 of `AGENTS.md` makes a limit an application can observe an option. Are these limits of the model, with these values, and is the depth of owned types bounded too? |
| **Answer** | The owner, 14 November 2026, through the planner's session: a declaration is at most 32 deep, counted through collections and owned types together; a deeper one is `InvalidSchema` with the field named, in a descriptor and in a saved schema. It is a fixed rule of the schema language and not an option: a schema is compiled by a static call outside any instance, and it has to mean the same on every node; principle 9 speaks of the limits of a running instance. 32 and not 64, because a descriptor cannot reach 64 and the bound could then not be tested exactly. The planner, on the second point: a body longer than one array can hold is damage, `InvalidSchema`, with no setting |
| **Where the rule lives** | The brief of S03 in the [document of Epic 1](epic-1/README.md); the number is stated in the documentation of `LatticeValueDeclaration`. Principle 9 of `AGENTS.md` now says which limits it speaks of: the coordinator worded that sentence from the owner's reasons above and reported it to the owner. The coordinator, after review round 2 of S03: a descriptor whose text is nested deeper than 128, far deeper than any descriptor of a schema can be, is refused as a whole, `InvalidSchema`, without a field named, so that a small text never takes long to refuse. This narrows "with the field named, in a descriptor" of the answer above to a declaration the text can hold, at most 124 deep; it is the coordinator's decision, reported to the owner with the close of S03 |

### Q30. What the members of the arena do where the brief of S04 does not say

| | |
| --- | --- |
| **Found** | 15 November 2026, contract of Epic 1, sprint S04 |
| **Question** | The brief of S04 names the types and members of the arena and leaves open what several of them do: when a root handle is current and where generations start; which state a new root entry has; what a new block holds; which exception each refusal is; what the constructor of `Arena` refuses and what the memory limit bounds; what each counter counts; in which order space is taken and when an emptied segment is freed. `RootHandle` had no constructor, so the test of an exhausted generation could not name its slot. Later sprints were touched too: what `DescriptorOffset` counts from, who moves the state of a root entry, what `LastMutationSequence` is |
| **Answer** | The planner, 15 November 2026, from the engine contract, the arena protocol and Q17, reported to the owner in the planner's session. The readings are written out in the brief of S04; `RootHandle` gets the constructor `RootHandle(uint generation, uint slot)`. Three of them are nearest to a choice: the payload of a new block is not zeroed, the memory limit is required, and an emptied segment beyond the reserve is freed inside `Free` until S23 brings the background release. Two things wait for the contracts of their stages and are the planner's to place: in S13 a shared-text block carries the handle of its text entry in `BlockHeader.Root`, told apart by `Kind`; in S20 a member of the arena changes the length of a live block and the counters with it |
| **Where the rule lives** | The briefs of S04, S05 and S06 in the [document of Epic 1](epic-1/README.md) |

### Q34. What the members of the root layout do where the brief of S05 does not say

| | |
| --- | --- |
| **Found** | 15 November 2026, contract of Epic 1, sprint S05 |
| **Question** | The brief of S05 names the types and members of the root layout and of the reference fixture and leaves open what the tests have to state: the formula of the fixed part, what `Compile` does with a field it cannot store yet, where a value of each size goes and what a directory holds, which member serves an Enum with an unsigned underlying type, the errors of a wrong field, of a value out of range and of reading a null, null against missing at `Complete`, the stored encoding of text and the byte order, what the size limit of an entity counts, the life of a writer, what a reader checks, what `LayoutVersion` is, and what of the fixture the engine contract does not give |
| **Answer** | The coordinator, 15 November 2026, from the engine contract and the decisions named in the brief; the planner's session could not be reached, and the readings are reported to the owner with the close of S05. They are written out in the brief of S05. Nearest to a choice: the fixed part is packed without padding; an entity is measured as its fixed part plus the encoded bytes of its String and Binary values, and one of exactly the limit is stored; a field is set once; `Compile` refuses an entity type with a field S05 cannot store with `NotSupportedException`; `LayoutVersion` is 1 |
| **Where the rule lives** | The brief of S05 in the [document of Epic 1](epic-1/README.md). What the readings leave to later sprints is entry Q35 |

### Q32. When does S06 release the entry of a deleted root?

| | |
| --- | --- |
| **Found** | 15 November 2026, review of Epic 1, sprint S04 |
| **Question** | The brief of S06 said, by the answer to Q30, "`Release` follows when the claims of S07 are gone". The brief of S07 does not mention claims; the first that does is S08. So the agents of S06 could not tell what S06 does with the entry of a root whose delete was published: release it at once, or keep it `Deleted` until S08 |
| **Answer** | The planner, 15 November 2026, from the milestone contract, "Reader protection, publication and compaction": the lookup claim of a read by key belongs to S06, because a read of S06 runs while a writer replaces or deletes. The entry of a deleted root is released when no claim is held on it: at once when there is none, otherwise by the reader that drops the last one. S08 adds the claims of an enumeration |
| **Amended** | 16 November 2026, with the owner's decision on deferred reclamation: there are no claims; the entry of a deleted root is retired and released once the reads that could see it have left. After the deletes have returned and a drain with no read in progress, the table holds no entry of a deleted entity |
| **Where the rule lives** | The brief of S06 in the [document of Epic 1](epic-1/README.md), "Types and members" and Acceptance |

### Q36. Exception X3 does not name the tests of the reference fixture

| | |
| --- | --- |
| **Found** | 15 November 2026, review of Epic 1, sprint S05 |
| **Question** | The brief of S05 makes `ReferenceFixture` an internal type of the measurement program and asks for a test of its digest. `Moltaro.Lattice.Engine.Tests` therefore references the program and has friend access to it. Exception X3 spoke of the test projects reaching into the engine and of the measurement program reaching into the engine; it did not say that a test project reaches into the measurement program. Is X3 worded to cover it, or does the fixture get another home? |
| **Answer** | The owner, 15 November 2026, through the planner's session: X3 is extended, and the fixture stays where the brief of S05 put it. The other option, moving the fixture into the shared test project, would have made the measurement program depend on a project meant for tests only |
| **Where the rule lives** | Exception X3 in the [exceptions to the rules](exceptions.md), mirrored in `AGENTS.md`, "Tests And Samples" |

### Q29. Does a property bind when its set accessor is not public?

| | |
| --- | --- |
| **Found** | 14 November 2026, documentation of Epic 1, sprint S03 |
| **Question** | By the answer to Q14 the property of a field is "an instance property with get and set". The binding requires the get accessor to be public and accepts any set accessor: private, protected or `init`. Is a set accessor that is not public accepted, which lets an application keep its entity classes closed for writing, or is a public set required? The review of S03 found two more edges of "the property C# finds by that name": a class that overrides only the getter of a virtual property is `BindingFailed`, although C# sees a get and a set there; and a public field that hides a property of the base class is not seen, so the property of the base class binds |
| **Answer** | The owner, 15 November 2026, through the planner's session: a property binds with a set accessor of any accessibility, and that becomes a promise of the contract. *Not chosen:* a public set, a shorter rule that would stop immutable classes and records with `init` from binding. The planner, as consequences of Q14: a class that overrides only the get accessor of a virtual property binds and is set through the accessor of its base class; a class in which a public field hides a property of its base class is `BindingFailed`. The generator of typed views (S22) reads and never sets, so nothing more follows for its contract |
| **Where the rule lives** | The remarks of `ILatticeDatabase.Set<TEntity>()` and the brief of S06 in the [document of Epic 1](epic-1/README.md), which carries the change under decision O16 |

### Q37. From which source the engine reads the memory available to the process

| | |
| --- | --- |
| **Found** | 15 November 2026, review of Epic 1, sprint S05 |
| **Question** | By decision O17 the default of the instance memory budget is half of the memory available to the process: the limit of its container, or the physical memory of the machine. The brief of S09 named `GC.GetGCMemoryInfo().TotalAvailableMemoryBytes` as the source. Measured on .NET 10: on a host without settings it reports the physical memory; in a container limited to 1 GiB it reports 805,306,368, which is 75% of the limit, the default heap limit of the garbage collector; with `DOTNET_GCHeapHardLimit` or `GCHeapHardLimitPercent` it reports what that setting gives. So the default budget in a 1 GiB container would be 384 MiB and not 512 MiB, and a GC heap setting would scale the budget of the native arena, which the decision on write admission says it is not. Does the engine read the limit of the container itself, or does the owner accept what the runtime reports and the three sentences of O17 say so? Two smaller points of the same texts: the sentences "No numeric defaults … are selected" and "No runtime setting or numerical memory default is chosen" of the decision on write admission stand above the owner's addition and read as contradicted; and `Validate` of S09 compares `MaxEntitySize` and `WriteQueueMemoryLimit` with `MemoryLimit` without saying that it is the limit in force when `MemoryLimit` is null |
| **Answer** | The owner, 15 November 2026, through the planner's session: the default of the instance budget is half of what the .NET runtime reports as available, `GC.GetGCMemoryInfo().TotalAvailableMemoryBytes`, and the texts say plainly what that figure is — the physical memory on a machine without limits, by default three quarters of the limit in a container, less when a heap hard limit of the collector is configured. *Not chosen:* keeping the decision exact with platform code of the project's own for cgroups and job objects. The default is a convenience; production, the gates and anyone who limits the heap of the collector set the limit explicitly. The two smaller points the planner answered on the same day: the two sentences of the decision on write admission point forward to the owner's addition, and `Validate` compares with the limit in force |
| **Where the rule lives** | Decision O17 and the brief of S09 in the [document of Epic 1](epic-1/README.md), the engine contract, "Initial bounded settings", and the decision on write admission |

### Q38. What the engine database does where the brief of S06 does not say

| | |
| --- | --- |
| **Found** | 15 November 2026, contract of Epic 1, sprint S06 |
| **Question** | The brief of S06 leaves open what the tests have to state: which of the tests of the three classes run on the engine; what `Create` does with options the engine does not serve; the states of an instance; what a position and a revision are; the limits before S09 makes them options; everything the engine refuses until a later sprint and at which call; how an enumeration behaves until S08; sessions and the write batch on a master; what "the returned copy" of a read is. Two statements of the Acceptance could not be read by a test: the count of the table of root entries, and the sequence of a position, which is internal to the core |
| **Answer** | The planner, 15 November 2026, from the engine contract, the retry protocol and the decision on mutation commands: the contract author's readings stand as proposed and are written out in the brief; `EngineCounters` gains `RootEntries` and `PublishedSequence`; what an application sees of a position is stated by a scenario test through the public API, and the numbers by a test of the engine under X3, with no friend access added. One point was not a gap but a disagreement between a test and an accepted decision and went to the owner as Q39 |
| **Where the rule lives** | The brief of S06 in the [document of Epic 1](epic-1/README.md), "Types and members" and Acceptance |

### Q39. Does a delete that deleted nothing move the position?

| | |
| --- | --- |
| **Found** | 15 November 2026, contract of Epic 1, sprint S06 |
| **Question** | `ConsistencyTests.Every_result_carries_a_position`, written for the placeholder before the design was transferred, asserts that a delete of an absent key returns the position the database had (`Assert.Equal(inserted.Position, nothingDeleted.Position)`), and the plan requires that test unchanged in S12. The decision on mutation commands ("assigns successful no-ops a retained result and stream position"), the engine contract ("receive a durable result and stream position") and the retry protocol say a successful no-op advances the position, and S11 has `EffectKindEnum.Unchanged`. It is a disagreement between a test of the contract and an accepted decision, which `AGENTS.md` makes a finding for the owner. The planner recommends the accepted decision: a no-op gets a position of its own and the revision of the entity stays, which changes one assertion of that test, by the test author, with the owner's word |
| **Answer** | The owner, 15 November 2026, through the planner's session: a write that changes nothing has a position of its own, as the accepted decision says. Every accepted operation has its place in the history, a retry returns its own position, and the retry protocol stands as it was checked on PostgreSQL; the cost is an empty entry in the journal and one changed assertion. *Not chosen:* the position stays and the retry protocol is reworked for a receipt without a position. The placeholder is left as it is until S12 removes it |
| **Where the rule lives** | The briefs of S06 and S12 in the [document of Epic 1](epic-1/README.md): the engine publishes such a write at a position of its own from S06 on, a test of it runs on the engine only until S12, and S12 changes the one assertion of `ConsistencyTests.Every_result_carries_a_position` and the documentation of `LatticeWriteResult.Position` |

### Q41. Where is text that is not well-formed refused?

| | |
| --- | --- |
| **Found** | 15 November 2026, review of Epic 1, sprint S06 |
| **Question** | The engine of S06 refused text that is not well-formed in its root writer, after the conditions of a write: with a stored entity and a lone surrogate in a field, an insert of the same key was `DuplicateKey`, a replace of an absent key `NotFound`, a wrong revision `RevisionConflict`, and only a write that passed them was `ValidationFailed`; for an entity type the engine does not store yet the write was `NotSupportedException` before any text was looked at. The placeholder accepted such text, and the public documentation, which lists what is `ValidationFailed` and says that validation comes first, did not mention it. Is it a validation of the contract, made by the core on both implementations, or a refusal of the engine alone? |
| **Answer** | The planner, 15 November 2026, from rules that stand: `AGENTS.md` puts a check that needs no engine into the contract; Q25 fixes the order — arguments, validation, then the conditions and the refusal of what is not implemented; Q04.1 and R10 say malformed Unicode is refused and never replaced. The validation of the core checks it at a write and at adding to a batch, at every depth, on both implementations; the root writer keeps its own refusal as the guard of the stored form; a key given as an argument that is not well-formed is `ArgumentException` |
| **Where the rule lives** | The brief of S06 in the [document of Epic 1](epic-1/README.md), "Types and members" and Acceptance, and the remarks of the public documentation that list `ValidationFailed` |

### Q43. A large value is copied once more than it has to be on its way into the engine

| | |
| --- | --- |
| **Found** | 15 November 2026, implementation of Epic 1, sprint S06 |
| **Question** | The engine copies a value once, into native memory. Before that the access layer of the core copies a Binary value again: by class the capture of an object clones the array, and by name the record copied it when it was set and the submission clones it a second time; a write of an entity with a 32 MiB Binary value allocates 32.5 MiB of managed memory that nothing keeps. Does the engine get a capture of its own without the copy, and what does the contract say of an input that is changed while its write runs? Two smaller observations of the review: an insert takes the catalog gate exclusively up to three times, and the encoding of the values runs under the lock of the writes |
| **Answer** | The planner, 15 November 2026, from the accepted decision "Stable write inputs until completion": an application keeps the input of a write unchanged until the write completes, so the engine takes the values as the caller gave them and copies each once, into the arena, with no managed copy of a Binary value on the way; an input changed while its write runs gives a stored value that mixes the two states, never a damaged database. The write batch keeps its copy until S17. The two observations become rules of S09, checked by its reviews: the values are encoded outside the lock that orders writes, and an insert takes the catalog gate exclusively once, at publication |
| **Where the rule lives** | The brief of S09 in the [document of Epic 1](epic-1/README.md), and from S09 the remarks of the write members |

### Q44. What does a running enumeration do after the database was closed?

| | |
| --- | --- |
| **Found** | 15 November 2026, tests of Epic 1, sprint S06 |
| **Question** | The contract says that an operation after a close is `ObjectDisposedException`, and says nothing of an enumeration that was started before the close and is continued after it. On the engine the next step is `ObjectDisposedException`; on the placeholder the enumeration goes on from what it took when it started. Which is the contract? |
| **Answer** | The planner, 15 November 2026: the next step fails with `ObjectDisposedException`, as every operation after a close does; an enumeration never goes on over a closed database. The placeholder is not changed, so the test runs on the engine only until S12 |
| **Where the rule lives** | The brief of S08 in the [document of Epic 1](epic-1/README.md) |

### Q42. Reads by key do not scale with threads

| | |
| --- | --- |
| **Found** | 15 November 2026, review of Epic 1, sprint S06 |
| **Question** | With 100,000 entities and no writer the engine of S06 reads about 2.3 million entities by key per second on one thread and 1.5 to 2.0 million in all on 8 to 16 threads. What bounds it is the shared acquisitions of the reader/writer gates: the counter of the close barrier, the catalog gate taken twice for a read, and the stripe of the root. It is the synchronization the engine contract prescribes as the initial one, and gate G2 asks for 10,000 reads per second, so no rule was broken. Does the scaling matter, and when is it dealt with? |
| **Answer** | The owner, 15 November 2026, through the planner's session: reads by key have to scale with threads, and the work is done in S08, where the gate of the index changes anyway, not judged at S25. That more threads read less in total is a very bad signal. The implementer of S08 studies in their source how open-source databases that read fast on many threads protect a read, and repeats a solution that is proven there; how many protections there are and how fine they are is decided by those systems and by measurement, not by a stated preference. The guarantees do not move |
| **Amended** | 16 November 2026, the owner: deferred reclamation by epochs, for reads and for the index, after a first implementation whose writer waited for the reads was stopped. The rule is in the arena protocol, "Deferred reclamation, 16 November 2026" |
| **Where the rule lives** | The brief of S08 in the [document of Epic 1](epic-1/README.md); S25 checks the read mix against what S08 reached |

### Q45. A write batch tells two spellings of one key apart

| | |
| --- | --- |
| **Found** | 15 November 2026, tests of Epic 1, sprint S07 |
| **Question** | A batch takes one operation per entity and refuses a second one for the same key when it is added. It told entities apart by the key as given, so for a String key compared without case "Main" and "MAIN" were accepted as two operations on one entity. Is the second operation refused at adding, under the comparison of the key? |
| **Answer** | The planner, 15 November 2026, from standing rules: yes. The schema is the authority and declares the comparison of the key; the contract says one operation per entity, not per spelling; and a check that needs no engine belongs to the contract. Two operations address one entity when their keys are equal as the schema compares them, an integer key by its value whatever its width |
| **Where the rule lives** | The remarks of `ILatticeWriteBatch`, and the brief of S07 in the [document of Epic 1](epic-1/README.md), which carries the change |

### Q46. Which keys are equal without case depends on the globalization mode of the process

| | |
| --- | --- |
| **Found** | 15 November 2026, review of Epic 1, sprint S07 |
| **Question** | A String key compared without case followed `StringComparison.OrdinalIgnoreCase` of .NET, and what .NET holds equal under it differs between ICU, NLS and invariant globalization and with the version of the Unicode data. Nothing recorded the mode, so two nodes, or a saved database and the process that opens it, could hold different entities equal. Is the mode fixed and checked, or does the engine bring a case mapping of its own? |
| **Answer** | The owner, 15 November 2026, through the planner's session: a case mapping of Lattice's own, a fixed versioned table in the core. *Not chosen:* recording the globalization mode and refusing another; leaving it until S10 |
| **Where the rule lives** | The decision on strings, Q04, the addition of 15 November 2026; the brief of S07 in the [document of Epic 1](epic-1/README.md) carries the work |

### Q47. Does the notice of the Unicode data travel inside the package?

| | |
| --- | --- |
| **Found** | 15 November 2026, review of Epic 1, sprint S07, round 2 |
| **Question** | The core library carries the case table, data derived from `UnicodeData.txt` of Unicode 16.0.0, and the Unicode licence asks that its notice appear with copies of the data. A package was built with `README.md` only. Is the notices file packed with the core library? |
| **Answer** | The owner, 16 November 2026, through the planner's session: yes. `THIRD-PARTY-NOTICES.md` is packed into the package of the core library beside `README.md`; the repository file stays |
| **Where the rule lives** | The build settings in `src`; carried by S08, part 1 |

### Q48. Can the selected map of the primary index be read while the writer changes it?

| | |
| --- | --- |
| **Found** | 16 November 2026, the planner, with the owner's decision on deferred reclamation; for Epic 1, sprint S08, part 1 |
| **Question** | The decision on index structures selected `UnorderedMapSlim` of `Arc.Collections` and foresaw readers on the old map only during growth. The owner's decision of 16 November 2026 asks for lookups during every change. Can that map be read safely while the one writer changes it? |
| **Answer** | No: its own remarks require external synchronization whenever a writer is present, and the planner read the code at the pinned commit to the same end. The owner, 16 November 2026, through the planner's session: the primary index becomes a hash table of the engine's own, modelled on the hash index of Garnet/Tsavorite; and where the engine can replace a package by its own structure written after an established open-source one, it does. Whether `Arc.Collections` leaves the engine altogether is settled with the ordered indexes of S14; until then the reference, the pin test of Q3 and the sentence of `AGENTS.md` stay |
| **Where the rule lives** | The decision on index structures, the addition of 16 November 2026; the brief of S08 in the [document of Epic 1](epic-1/README.md) |

### Q49. Does a partial update change a published root in place?

| | |
| --- | --- |
| **Found** | 16 November 2026, with the design of Epic 1, sprint S08, part 1 |
| **Question** | "Fixed-width fields may change in place under exclusive access" was an accepted decision. Reads now take no exclusion, so a reader would see a root half changed. Does a partial update copy the root block and publish it like a replace, or does a root carry a sequence that every read checks? |
| **Answer** | The owner, 16 November 2026, through the planner's session: a published root is never changed. A partial update builds a new root block with the changed fields, shares the value blocks it does not change, publishes it as a replace does and retires the old root block; a read checks nothing more. The owner's rule with it: when a design choice trades the cost of a read against the cost of a write, the read wins, as long as writes stay above their targets |
| **Where the rule lives** | The decision on memory and access, the addition of 16 November 2026; the arena protocol, "Deferred reclamation". The contract of S20 says who owns a shared value block and reports the cost |

### Q50. Keys chosen to share one hash make reads of them slow

| | |
| --- | --- |
| **Found** | 16 November 2026, review of Epic 1, sprint S08, part 1, round 2 |
| **Question** | The primary index hashed Int64 and Guid keys through a mixing function without a seed that can be inverted, so whoever chooses the keys could put many on one 32-bit hash: memory stayed bounded and every key was found, but a read of one of them walked the chain, 287 µs against 0.2 µs. Does the index get a seed of its own per instance? |
| **Answer** | The planner, 16 November 2026, from standing rules: yes. The cost is one word of state and one operation per hash; nothing a node shares depends on the hash; and "nobody outside chooses the keys" is something the database cannot know of an application. Each instance draws a seed when it opens; every hash of the primary index uses it, for every key type and both comparisons; the seed is never stored, sent or shown; the order of an enumeration is unspecified |
| **Where the rule lives** | The brief of S08, part 2 in the [document of Epic 1](epic-1/README.md), which carries the work |

### Q51. A read by name boxes a numeric key

| | |
| --- | --- |
| **Found** | 17 November 2026, an outside review of `main` after Epic 1, sprint S09 |
| **Question** | The members of `ILatticeSet` take a primary key as `object`, so a read by name of an integer or a Guid key allocates a box on every call: 2,400,000 bytes for 100,000 reads of absent Int64 keys, against 0 through a class. The brief of S06 had left the box out of the measured read as the caller's allocation. Is that the contract? |
| **Answer** | The planner, 17 November 2026, on the rules of `AGENTS.md`, reported to the owner: no. A signature that forces boxing per call on a read path is a defect of the contract, and access by name is not a second-class path. Every member by name that takes a primary key gets a form that takes it without a box; the shape — a generic key parameter, or overloads for the key families — is chosen by a figure in the contract step |
| **Where the rule lives** | The brief of S09, part 2 in the [document of Epic 1](epic-1/README.md), which carries the change; the sentence of the brief of S06 is corrected |

### Q53. A fresh insert found by a search before a read by key finds it

| | |
| --- | --- |
| **Found** | 21 November 2026, the breaker of Epic 1, sprint S15, part 1, by reading, not probed |
| **Question** | `ChangePublisher.InstallNew` installs the secondary entries of a new entity first, and `Install` stores its stamp and marks it live before the entry of the primary index. For a few instructions a search can return a fresh insert at the position of its write while a read by key of it still finds nothing, at the position before. Each answer is true at its own position, and a read in a session waits on the clock and finds it. Is this acceptable, or must a new entity become visible to every kind of read at once? |
| **Answer** | Answered by the planner, 23 November 2026: closed by S17, part 2, point 2. The publication stores every member, an insert included, with its final stamp and publishes the position last, and a read does not accept a stamp above the position; so a search and a read by key see a fresh insert from the same position, and neither sees it before. The breaker of S17, part 2 held it on a master with single writes, and the tests of point 2 hold it on a child |
| **What the code does** | As the brief of S17, point 2 says (`ChangePublisher`, `EntityTable`), since S17, part 2 |
| **Where the rule lives** | The brief of S17 in the [document of Epic 1](epic-1/README.md); `docs/decisions/document-model.md`, "Atomic WriteBatch within one database" |

### Q55. Should a value written by name be bound as a part of a search key is?

| | |
| --- | --- |
| **Found** | 21 November 2026, the architect's review after Epic 1, sprint S15, part 2 |
| **Question** | A search binds a value by the allowlist of Q07.3.6: an integer of another width, any integer for a Decimal, an integer a Float32 or a Float64 holds exactly, a Float32 for a Float64 and a Float64 that converts back to itself. A value written by name is accepted only in the type of the field, or as an integer of another width that fits. So `record["Price"] = 5` is refused for a Decimal field, where `IndexKey.Equal(5)` finds the entity. Is the difference meant? |
| **Answer** | Decided by the owner, 21 November 2026, in the planner's session: one rule. A value given by itself in a write by name, the value of a field of a record or of an owned value, is bound by the allowlist of Q07.3.6, as a part of a search key is; the elements, keys and values of a collection stay as declared, and a primary key keeps its own rule, since a key is an integer, a String or a Guid. Built in S18, which works on the values written by name |
| **What the code does** | The one rule: `FieldValues.Normalize` takes a number as a part of a search key takes it, by the code of `IndexValue` (`TryConvertTo`), as the remarks of `LatticeRecord` state |
| **Where the rule lives** | The remarks of the indexer of `LatticeRecord`; `docs/decisions/queries.md`, Q07.3.6, for a search |

### Q56. Where the decision on unique indexes and the engine no longer say the same

| | |
| --- | --- |
| **Found** | 22 November 2026, the study of Epic 1, sprint S16 |
| **Question** | Two sentences of `docs/decisions/unique-indexes.md`. (1) Step 4 says "Remove old keys before installing final entries". Since S14 the engine installs the new entries before the root is stored and removes the old ones after the position; a reader sees no duplicate, because an entry is checked against its root, but inside the publication of a batch a unique tree may hold two entries of one key for a moment. (2) The record names `OrderedMultiMap` of a package; the engine has its own `OrderedTree`. Is the guarantee "readers cannot observe an intermediate duplicate" what the record means to keep, with the order of the two steps free? |
| **Answer** | Decided by the owner, 22 November 2026, in the planner's session: yes. The guarantee is the reader's, that no reader observes an intermediate duplicate; the order in which old keys are removed and final entries installed is not part of it. The two sentences of the decision record are corrected to say so; the engine does not change. The study of S17 takes the guarantee as it stands for the publication of a batch |
| **What the code does** | New entries before the store of the root, old ones after the position (`ChangePublisher`), since S14 |
| **Where the rule lives** | `docs/decisions/unique-indexes.md`, "Master validation and publication"; `docs/design/write-path.md` |

### Q57. Is the barrier of the decision on the write batch a guarantee or a means?

| | |
| --- | --- |
| **Found** | 22 November 2026, the study of Epic 1, sprint S17 |
| **Question** | `docs/decisions/document-model.md` says a batch is published "behind an exclusive database barrier", that every protected access cooperates with it and that "existing protected users drain before batch publication", and leaves the gate to engineering. The study proposes no barrier: every member is stored with its final stamp, the position is published last, and a read that meets a stamp above the position waits as it waits at the mark. A reader then sees all of a batch or none, a read of an entity that is not a member is never held, and nothing drains. Is the guarantee "all or none, and no position before all is visible", with the barrier as one way to keep it? |
| **Answer** | Decided by the owner, 22 November 2026, in the planner's session: yes. The guarantee is that a reader sees all of a batch or none of it and that no answer carries its position before all of it is visible; the barrier was a means. The engine keeps the guarantee with the protection of reads and the stamps it has, by publishing the position last; no read of an entity that is not a member is held, and nothing drains. The sentences of the decision record are corrected to say so |
| **What the code does** | Since S17, part 2: every member is stored with its final stamp and the position is published last; a read that meets a stamp above the position waits (`ChangePublisher`, `EntityTable`) |
| **Where the rule lives** | `docs/decisions/document-model.md`, "Atomic WriteBatch within one database"; `docs/design/arena-protocol.md`, the write batch extension |

### Q59. Reading several entities linked by references as one consistent set

| | |
| --- | --- |
| **Found** | 22 November 2026, the owner, in the planner's session |
| **Question** | A read is coherent for one entity, and several reads are not a snapshot (principle 3). An application that reads a set of entities linked by references, not owned values, can therefore combine states of different positions, and with ranges it also meets phantoms. The case is rare. How does an application read such a set while nothing writes to it? |
| **Answer** | Decided by the owner, 22 November 2026: the engine does not grow a snapshot of several reads or a transaction of an application; that would cost reads or memory in its core. The application solves the case itself, and the database gives it a synchronization object for it: advisory locks, as in PostgreSQL, exclusive and shared, arbitrated by the master and asked for from any node (S34A in Epic 1). Two ways exist without it: what must be read as a whole is one entity with owned values; or a root entity whose revision every writer of the set changes in the same write batch, which a reader reads before and after the set and reads again when it changed (possible from S17 on, the read stays local) |
| **What the code does** | [S34A](epic-1/sprints/s34a.md) grants named locks on a master and its children. A child waits for the grant position before returning a handle. Each read is coherent by itself. |
| **Where the rule lives** | [Named advisory locks](../decisions/advisory-locks.md) and [document consistency](../decisions/document-model.md#computation-stability-v1-boundary-and-deferred-locks). Only cooperating callers participate. |

### Q58. Which member of a batch is the failing one when two of them claim one unique value

| | |
| --- | --- |
| **Found** | 22 November 2026, the study of Epic 1, sprint S17 |
| **Question** | `UniqueIndexTests` assert the number of the failing member against a published owner. For two members of one batch that claim the same value no test and no document names it |
| **Answer** | Taken by the planner, 22 and 23 November 2026, for the owner to read at the close of the sprint. A batch is judged in two phases. First each member against the state before the batch, in the batch's order: the first member that fails a condition of its own, a revision, a key that must be absent or present, is reported. Only when every member passes is the state the batch leaves judged for unique values, since that state does not exist before: the member with the lowest number among those that violate is reported, so of two members that claim one value the later, since the earlier alone would be accepted, and against a published owner that no member frees the member that claims; for one member that violates several indexes, the index declared first in its entity type. A refusal for memory is of the batch as a whole and names no member. Read and accepted by the owner, 23 November 2026 |
| **What the code does** | As the brief of S17 says |
| **Where the rule lives** | The brief of S17 in the [document of Epic 1](epic-1/README.md) |

### Q63. Does a List have a bound of its own?

| | |
| --- | --- |
| **Found** | 24 November 2026, the study of Epic 1, sprint S18 |
| **Question** | The stored form of S18 gives a List one directory level, so a List holds at most 268,173,376 bytes of packed elements (33,521,672 Int64) or about 3.3 million elements that hold text. The contract states no bound for a List; O19 names only String and Binary, and O20 allows a limit only where the engine cannot work without one |
| **Answer** | Decided by the owner, 24 November 2026: the bound is stated in the contract, as the bound of a String is; a second directory level is built when an application needs a larger List. The planner reads it so for a Map and a Set, for the owner to read: their bound is the bound of a List of their entry records, and for a hashed form also of its lookup, as the study of S19 computes (a Set of String 3,348,892 members; a Map of String to String 1,674,446 entries; a Set of Guid and a Map of Int64 to Int64 16,760,836; a Set of Int64 23,465,170, bound by its lookup) |
| **What the code does** | S18 enforces the List bound. S19 enforces the smaller of the entry layout and lookup bounds for Maps and Sets. A write above a bound fails with `ValidationFailed`, including when adding a member to a batch. |
| **Where the rule lives** | The remarks of `LatticeFieldTypeEnum.List`, `Map` and `Set` and the briefs of S18 and S19 in the [document of Epic 1](epic-1/README.md) |

### Q60. Which comparer do the `Dictionary` and the `HashSet` have that a read gives an entity class?

| | |
| --- | --- |
| **Found** | 23 November 2026, the review of the contract of stage 5, part 1 of Epic 1 |
| **Question** | For a record the remarks of `LatticeValueDeclaration.ValueType` state that a Map or a Set read back has the comparer of the schema. For a class, the table of `ILatticeDatabase.Set<TEntity>` names only `Dictionary<K, V>` and `HashSet<T>`. With a key compared without case, a copy built with the default comparer finds by lookup what the database does not, or misses what it finds |
| **Answer** | Answered by the planner, 24 November 2026, for the owner to read: the collections a read gives, to a record and to a class alike, have the comparer of the declaration of their key or element, so that a lookup in what was read finds what a lookup in the database finds. For text that is the schema's own comparison, as an `IEqualityComparer<string>` of the engine's, never `StringComparer.OrdinalIgnoreCase`, which is another comparison; the remarks say so in one sentence. `StringComparer.Ordinal` for Ordinal text only with a figure |
| **What the code does** | Since S19 a read returns a `Dictionary` or `HashSet` sized to the collection, with equality from the declaration of its key or member. Both access forms use this rule, including for the String key of a reference. |
| **Where the rule lives** | The brief of S19 in the [document of Epic 1](epic-1/README.md) |

### Q65. Which properties does a view project without a schema file?

| | |
| --- | --- |
| **Found** | 25 November 2026, independent review of the S22 contract |
| **Question** | A CLR class can inherit both a stored property and a UI-only property from an external assembly. `Set<TEntity>()` binds only the fields declared in a schema. The generator needs to know which properties to project when the application supplies its schema only at runtime. |
| **Answer** | Taken by the coordinator and confirmed by the planner, 25 November 2026. A view can explicitly omit a CLR-only path. The first view still verifies that every field the database declares is projected. |
| **Where the rule lives** | [The S22 contract](epic-1/sprints/s22.md#s22--typed-protected-views) |
