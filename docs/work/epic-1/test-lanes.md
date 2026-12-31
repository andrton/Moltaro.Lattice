# Test lanes

| Lane | Contains | Runs locally | Runs in CI |
| --- | --- | --- | --- |
| Default | Contract tests, engine component tests, master and children in one process over loopback TCP, each listening socket at an address of its own and a port the system chooses, allocation tests | `dotnet test` from `src`; no service needed; about seven minutes on the workstation | The required `build`, `windows` and `arm64` jobs; the tests take five to seven minutes in each, most of it the engine tests |
| PostgreSQL | `Moltaro.Lattice.PostgreSql.Tests`: shared provider and database scenarios, PostgreSQL layout, process death and catalog restart; since S28 and S29 also Durable commit, the saved base and recovery. The restart test of the Identity stores in `Moltaro.Lattice.AspNet.Identity.Tests` | With `LATTICE_TEST_POSTGRES` set to a connection string whose role may create databases. Every test class creates a database with a unique name and drops it; the Identity restart test creates a PostgreSQL schema with a unique name in the configured database and drops it. A test that restarts the server starts its own `postgres:18` container and needs Docker; without Docker it reports itself skipped with that reason | A job of its own on every pull request; a step starts a `postgres:18` container with `docker run`, sets the variable and runs the PostgreSQL tests, the Identity tests and the samples against it |
| Cluster | `Moltaro.Lattice.Cluster.Tests` starts `Moltaro.Lattice.TestNode` processes: one master and its children on loopback, with killing and reconnecting | With `LATTICE_TEST_CLUSTER=1` and the PostgreSQL lane enabled, because the master is Durable; three children by default | A job of its own on every pull request with three children; 5 and 10 children in a job started by hand |
| Ordering stress | Tests of the engine that state an order of stores readers that take no lock depend on, such as `Engine/Batches/Revisions/MemberRevisionUnderReadsTests`: writers and readers at full speed, every value read checked against one some write produced | With `LATTICE_ORDERING_STRESS=1`; about 11 seconds. On x64 it passes whatever the order of stores, since x64 keeps them in order; it can fail only on hardware that orders stores weakly | The `arm64` job sets the variable on every pull request; the rented ARM64 machine runs it as well in a start that changes the order of stores |
| Silent path | The probes in `Failures/GivenUp/Probes` of `Moltaro.Lattice.PostgreSql.Tests`: what a master with the default times rides out when the path to its store goes silent or loses its connection for good, over TLS and plain, and when a replaced master answers nothing any more. On the time of the machine | With `LATTICE_SILENT_RUNS` set to the number of repeats, each of which takes 40 seconds to 3 minutes, so not on the workstation. A proxy in front of a container stands for the path, or in front of the server that `LATTICE_SILENT_STORE` names, for a machine without containers; `_CUT`, `_MEND`, `_LOSE` and `_BESIDE` give a real path (`SilentPath`) | In a job started by hand, for a change of how the engine or the provider ends a call to the store |
| Loaded | The engine tests in Release, three times beside a busy loop on every processor, with the ordering stress | Not on the workstation: it takes every processor for up to an hour | `loaded.yml`, a workflow of its own: every night and started by hand, on Linux x64 and on Linux ARM64. Not a required check; a test that fails there is handled by the [failure rule](../process.md#cost-against-value) |
| Measurements | `Moltaro.Lattice.Measurements`, a console program: the fixture, the managed reference, the load profiles, the check of the machine. Not a test project | Started by hand with a manifest, the nodes in containers with limits; raw output under the ignored `src/.local` | A job started by hand, to see that it runs; a gate is judged only on the reference machine |

- A lane whose variable is absent reports its tests as skipped with the reason "the lane
  is not enabled". That is a missing prerequisite, not a hidden failure: CI enables
  PostgreSQL from S27 and the cluster from S35. The coordinator uses the
  same lanes when verifying a sprint locally.
- **An address of its own.** Every socket of a test that listens takes the next address of
  127.0.0.0/8 from `LoopbackAddresses` in `Moltaro.Lattice.TestSupport`, unless the address is what the
  test is about, and whoever dials it uses the whole address. The system soon gives a freed port of
  127.0.0.1 to another test, and a peer that still dials it reaches a stranger there; nobody else has or
  had an address of its own. This assumes that every address of 127.0.0.0/8 is local, as on Windows and
  Linux. macOS has 127.0.0.1 alone, so there the tests that listen need the other addresses added to its
  loopback interface first. A test asks for a port of the system's choice through `SystemPort`, which asks once
  more after the refusals that *A master that could not listen* and *A connect refused as an address in use*
  below explain: `Ask` for a bind to port 0, `AskAsync` for the open of a connection of Npgsql, and
  `ConnectAsync` for a connected socket, since a connect needs a new socket to ask again.
- **One clock.** `EngineTestInputs.Time` is the clock of a whole instance. Once a test names any clock, every clock it does not
  name follows `Time`, or stands still without it; a part that has to run on the time of the machine is given
  `TimeProvider.System` by name. A test that keeps two clocks apart says why. It moves a clock only once the timer it is
  about is armed (`ControlledTime.ArmCount`), since a timer armed later falls due late.
- **A call that never ends.** On a clock that stands still no time of the engine ends a call, so the test gives it the bound
  `TestWait.Bound`. A test that asks how a call ended uses `Eventually.EndsAsync`: an exception recorded around a wait with
  that bound would take the bound for the end of the call.
- **A reading at rest.** A test of the engine that reads what a node holds waits for `Settled.WaitAsync(master,
  children)` after the last write: a child still tells its master what it applied, and both release a request after its
  reply. A count of retired memory drains and reads in one call, `Drained` or `DrainedCounters`: the background
  maintenance retires memory at any time, on the time of the machine whatever clock the test names. A test that counts
  exactly what a held read keeps retired opens without the maintenance.
- The default lane runs in three jobs: `build` on Linux x64, `windows` on Windows x64 and
  `arm64` on Linux ARM64, a runner of four processors. The third was added on the
  owner's decision of 19 November 2026: reads take no lock and a write is published by
  one store, and the memory ordering of x64 hides a class of faults that ARM64 does
  not. A failure on ARM64 that the other jobs do not show is a finding about the engine
  first: it is reported with the name of the test before anyone changes the test.
  Longer race runs on a machine with many ARM cores are a later step.
- **Tests that depended on the load of the machine (19 November 2026).** Ten repeats of
  the suite in Release beside three other builds and suites on the workstation had three
  failures in replication tests, and twelve repeats on a quiet workstation none. Three
  tests raced one second of wall time and were given a hold the test controls or a wait
  of 5 s: `OpenTimeoutTests.Load_that_takes_longer_than_the_OpenTimeout_while_its_parts_keep_arriving_becomes_ready`,
  `IdleMasterTests` and `SilentPeerTests`; each then passed 50 of 50 under a loaded
  machine. The evidence is the margin of each wait, about 0.5 s before and at least 4.5 s
  now: the load of the author did not break the old tests either, so no failure was
  reproduced and then cured. Two failures stayed unexplained then, with what was ruled out: a
  master that could not listen, "the system lacked sufficient buffer space" (the suite
  holds about 28 listeners at its peak and leaves none behind a passing test), whose cause
  is given below since 30 December 2026, and one failure of `AnnouncedLengthTests` in the
  handshake, which has no short wait. The output of every repeat is kept, so that the
  next one has a name and a message.
- **What became of it (closed on 20 November 2026).** By the rule of the owner nothing
  open is handed on, so each item states its result:
  - *A handshake that failed once.* `AnnouncedLengthTests.Request_whose_frames_hold_more_than_it_announced…`
    failed in the handshake in one run of the engine tests in Debug on 19 November 2026,
    while two other agents built and ran suites on the workstation, and passed three of
    three alone; its message was not kept. Ruled out: a short wait in the test (it has
    none: bounds of one minute, timeouts of 30 s). Done: a soak of 500 runs of the
    replication tests of the engine, 244 tests a run, 250 runs in Debug and 250 in
    Release, four loops in parallel beside burners on every logical processor, the output
    of every run kept. It did not appear. Closed as not reproduced in 500 runs under load.
  - *A master that could not listen.* `ClosedFrameTests.Closed_that_is_not_valid_ends_the_connection_and_a_request_without_a_reply_in_IndeterminateOutcome`
    failed once in ten repeats in Release on the same day under the same load: the bind
    of the listening socket reported that the system lacked sufficient buffer space or a
    queue was full. Ruled out then: a leak of the tests (about 28 listeners at the peak of the
    suite, none left behind a passing test) and the range of ports (510 connections
    against about 14,000 ports under the heaviest load). It did not appear again in the soak.
    The cause of this error was shown on 30 December 2026, and it is no shortage. Windows
    gives out the ports it chooses, for a bind to port 0 and for a connect without a port,
    by one counter, from 49152 to 65534. When the counter comes to 65534 while a bound socket
    of any process has that port, that one call fails with this error (10055,
    `NoBufferSpaceAvailable`), and the next one gets 49152; an accepted connection whose
    listener is gone does not cause it. Windows 11 and Windows Server 2025 do so, Windows
    Server 2022 does not. The failure of 19 November fits it and was not itself examined
    again. A master at port 0, a child that connects, the provider and the tests now ask
    once more, at once (`RefusedPortTests`); a second refusal fails as before. The provider
    does not, after this error or the next one, when a host name has several addresses and the
    last one fails with another error: Npgsql reports only that one. Nor does a child after the
    next one, 10048: .NET goes on to the next address and reports only the last failure, so with
    a master named `localhost` that listens at `::1` alone the child sees 127.0.0.1 refuse the
    connection, its attempt fails and the usual pause follows. The helpers through which tests
    open a listening master report, when a socket error ends the open, the state of the system:
    the socket error, the commit charge and its limit, the available memory, the handles and
    threads of the process, and the listeners and connections of the machine (`ListenFailure`
    and `SystemState` in `Moltaro.Lattice.TestSupport`).
  - *A connect refused as an address in use* (10048, `AddressAlreadyInUse`). The end of the same
    counter has a second refusal, also shown on 30 December 2026. When a program ends a connection
    before its server does, Windows remembers the two addresses: Windows 11 and Windows Server 2025
    for two minutes, Windows Server 2022 for less than 35 s. A connect without a port that runs over
    the end, from 65534 on to 49152, is refused with this error when the system still remembers a
    connection from 49152 to the same server. The same socket is then refused again every time, and
    a new one gets a port. A connection that is still open there does not cause it. Windows 11 and
    Windows Server 2025 did so each time it was forced, Windows Server 2022 did not. In an
    application it takes a whole round of about 16,400 ports in those two minutes, some 137 a second
    over the whole computer. It made a test stand still for a minute while the ports were under
    pressure: the child's connect was refused, and its pause before the next attempt runs on a clock
    that stands still in that test. A child, the provider and the tests now ask once more after
    either error, by a new socket. A bind does not after this one: to a bind it says that the port
    is taken.
  - *Every port remembered: the same error, to any server, and not mended.* Measured on 30 December
    2026 with a program that for 300 s opened up to 1,000 connections a second to one server and
    ended each itself. On all three systems connects began to fail with 10048 after some 16,100
    connections, about 16 s. Of 299,993 connects 48,313 succeeded on Windows 11 and 48,474 on
    Windows Server 2025; on Windows Server 2022, which forgets sooner, 161,918 of 276,399 did. The
    program then turned to a new server, at 60 connects a second. Windows 11 and Windows Server 2025
    refused it from its second connect on, 3,547 and 3,557 times, for about 59 s, until the first of
    the earlier connections were forgotten; Windows Server 2022 refused none. So once every port is
    remembered, those two refuse a connect to any server. It is a limit of the system, and a second
    ask does not help. The next connects tell the two cases apart: here they fail as well, and in
    the case above the next one by a new socket succeeds.
  - *The step that forces the two refusals.* `RefusedPortTests` of the engine and of the provider lead
    the system to the end of its ports and skip when others ask for ports meanwhile, as they do in the
    suite. So the `windows` job runs the two classes once more after the suite, with nothing beside
    them; there a skip is a failure, and so is a run that finds no test. With `LATTICE_PORTS_ALONE=1` a
    case tries for 150 s, not 10 s, because the suite can leave ports the system still remembers. A
    failure of the step that begins with `FAIL_SKIP` says that the case could not be forced, and says
    nothing of the engine. Its message gives the addresses that have the ports of the end and the
    beginning, though not the process. If it gives none, look for another range of ports in a new image
    of the runner (`netsh int ipv4 show dynamicport tcp`) or for ports the system keeps back
    (`netsh int ipv4 show excludedportrange tcp`). The pull request waits until the cause is known and
    `EndOfPorts` can force the case again. A test that fails with error 10055 or 10048, or with "The
    attempt did not reach the listener", shows a refused call that was not made once more, or not by a
    new socket: a fault of the engine, the provider or `SystemPort`.
  - *A forwarded write the child did not apply in ten seconds.* `CancellationTests.Write_the_sender_has_not_taken_is_withdrawn_by_its_cancellation_and_never_executed`
    failed once in five repeats in Release on 19 November 2026, on the engine of `main`
    (the test and the engine unchanged by the change above), while another agent was
    building and measuring on the workstation: "The write is committed by the master at
    position …-1, but this child has not applied it: This node did not reach position
    …-1 within 00:00:10", from `Forwarder.WaitForApplicationAsync`. Ten seconds is long
    for a loaded machine, so this was examined as a defect of the engine first: a child
    that does not apply, or is not woken for, the first transaction after its load. No
    defect of the engine was found. The write that reported it was the setup write of
    32 MiB, which the sender had already taken, not the cancelled one: the withdrawal
    worked. Read with their lines and ruled out: a write between the end of a child's
    load and the start of its sender; the wake of the sender; a large transaction waiting
    in its middle; a follower that stopped, which would end the waiter at once with "lost
    its master"; a lost wake-up of the waiter in `PositionClock`, because the waiter
    publishes its target before it reads the sequence and the publication is followed by
    a full fence before the targets are read; a waiter for a position equal to the one
    just reached, which is woken; the withdrawn call left in the sender's queue, which is
    skipped. On the engine of `main`, 3,000 forwarded writes that each waited for its own
    application and 3,000 waits for the exact committed position all passed, and the test
    with the child's application held for 11 s fails with the identical message. Not
    reproduced in 484 runs: 200 of 200 alone, 259 of 259 beside 20 burners and a loop of
    the engine suite, 25 of 25 inside runs of the suite. On an idle machine the
    transaction arrives whole about 170 ms after the wait begins, so the failure needed a
    stall some sixty times longer; what stalled that one run is not shown. The defect was
    the test's: it put a write of 32 MiB under the default synchronization timeout of
    10 s, which is not what the test is about. Corrected: the tests whose setup is large
    (`CancellationTests`, `AcknowledgmentDuringARequestTests`, the test of 32 MiB of
    `MasterAndChildTests`, `ChildIndexTests`) open their child waiting beyond the bound,
    and the forwarding tests among them that put a write of 32 MiB through the child,
    `AcknowledgmentDuringARequestTests` and both tests of `CancellationTests`, report the
    child's applied position and the state of the system when that wait ends by a timeout
    (`ApplicationWait`).
  - *A read time limit of 100 ms against the machine.* `ReadLimitsTests.Cancellation_of_an_enumeration_under_read_limits_is_OperationCanceledException_and_never_ReadLimitExceeded`
    failed once with the workstation at full load, and
    `ReadTimeInsideTheEngineTests.Step_that_waits_inside_the_engine_longer_than_the_time_limit…`
    twice in 25 runs of the suite. The engine was right: it checks the token before every
    limit, and the step that failed was one whose token was not cancelled. The tests of
    the read time limit (`ReadLimitsTests`, `ReadTimeLimitTests`, `CancelledStepTests`,
    `ReadTimeInsideTheEngineTests`) now use times the test controls, kept once in
    `Moltaro.Lattice.TestSupport` (`ReadTimes`: a limit of 2 s, controlled waits of 3 s).
    The review showed with throwaway changes of the engine that they still catch what they
    exist for: counting the caller's time fails both tests of the limit; not counting the
    wait for a slot fails both tests of the time inside the engine; a cancelled wait that
    reports the limit first fails exactly the two cases meant for it. One order had no
    test, the token before the limits inside a round; it has one now, which fails ten runs
    of ten with the two checks swapped in the engine.
  - *An Applied ahead of the send that the master accepted.* `AppliedTests.Master_ends_the_connection_of_a_child_that_acknowledges_a_transaction_whose_last_frame_it_has_not_been_sent`
    failed once in the 500 runs of the soak: the master did not end the connection within
    the bound of one minute. The engine was right. Forced both ways on the engine as it
    is: a peer whose receive buffer is 64 MiB takes all 16 MiB with the last frame, so the
    master has queued the last frame, accepts the Applied and keeps the connection, which
    is the failure, deterministic; a peer whose receive buffer is fixed at 64 KiB before
    it connects holds 64 KiB, and the master ends the connection. The test rested on how
    much the loopback buffers of the kernel happen to take. That the window grew in the
    failing run is inferred, not reproduced: the default stayed 64 KiB in 20 of 20 tries
    under load. Corrected at the two helpers every such test goes through: `Peer` and
    both sockets of `LoopbackLink` fix their receive buffer at 64 KiB before they connect.
    Fifty runs of the replication tests under load followed, and none failed. On Linux a
    send buffer may grow to 4 MiB, so the cases of 8 MiB have a margin of about two there.
    Left, with its place: the first test of `ChildCloseTests` depends on the receive
    buffer of the engine's own child and has a margin of two over the largest window of
    Windows (16 MiB); S33 gives it a form that does not rest on it.
  - The evidence for the rewritten tests is the margin of each wait and the forcing
    experiments, not a failure reproduced and then cured, except where it says
    "deterministic".
- The `build` job keeps its name, because the ruleset of `main` requires that check. The
  PostgreSQL job and the cluster job become required checks too: the sprint that adds a
  lane adds its job to `.github/rulesets/main.json`, and the owner applies the ruleset.
- A crash test never kills a process the test run did not start, and never stops the
  PostgreSQL server of the machine; a server restart is tested against a container the
  test owns.
- Each project is created by the first sprint that needs it: the measurement program in
  S05, the PostgreSQL tests and the node program in S27, the cluster tests in S35.
- Measurements use a plain bounded harness, as the prototypes do; no benchmark package is
  added without the owner's decision.
