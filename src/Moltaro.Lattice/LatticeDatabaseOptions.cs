using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice;

/// <summary>
/// Configuration of one database instance. One instance opens one database; the
/// configuration is fixed for the instance lifetime.
/// </summary>
public sealed class LatticeDatabaseOptions
{
    /// <summary>
    /// The name of the database, the same on its master and on every child of it. Required for
    /// every role; there is no default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A name has one to 63 characters, each a lowercase ASCII letter, a digit, <c>-</c> or
    /// <c>_</c>, and starts with a letter: <c>orders</c> or <c>billing_eu-2</c>, for example. Names
    /// are compared exactly; nothing is trimmed and no case is changed. <see cref="Validate"/>
    /// refuses a missing name and a name that breaks this rule with
    /// <see cref="LatticeErrorEnum.InvalidConfiguration"/>.
    /// </para>
    /// <para>
    /// The name belongs to the database, not to a node: the master and all of its children carry
    /// the same name. An opening child refuses a master with another name: its open fails at once
    /// with <see cref="LatticeErrorEnum.InvalidConfiguration"/>, whose message names the address of
    /// the master and both names, and nothing is loaded. A Durable store keeps the name it was
    /// created with: an open under another name fails with
    /// <see cref="LatticeErrorEnum.InvalidConfiguration"/>, whose message names both names, and
    /// leaves the store as it was. A store is not renamed in place.
    /// </para>
    /// <para>
    /// The name is not a secret and authenticates nobody. It keeps a child from loading another
    /// database through a wrong address; it does not protect against a peer that lies about it.
    /// </para>
    /// </remarks>
    public string? DatabaseName { get; init; }

    /// <summary>
    /// Role of the instance. The default is <see cref="LatticeRoleEnum.Master"/>.
    /// </summary>
    public LatticeRoleEnum Role { get; init; } = LatticeRoleEnum.Master;

    /// <summary>
    /// Persistence mode. The default is <see cref="LatticePersistenceModeEnum.Durable"/>;
    /// <see cref="LatticePersistenceModeEnum.MemoryOnly"/> must be selected explicitly.
    /// A child must select <see cref="LatticePersistenceModeEnum.MemoryOnly"/>.
    /// </summary>
    public LatticePersistenceModeEnum PersistenceMode { get; init; } = LatticePersistenceModeEnum.Durable;

    /// <summary>
    /// The compiled schema of the database, see <see cref="LatticeSchema"/>. A MemoryOnly master
    /// requires it. A Durable master requires it to create a store. On reopen omit it to use
    /// the saved schema or supply an exact match, including names and version. A child
    /// receives the schema from its master and must not set it.
    /// </summary>
    public LatticeSchema? Schema { get; init; }

    /// <summary>
    /// Selects one persistent store. Required for a Durable master and refused with
    /// <see cref="LatticeErrorEnum.InvalidConfiguration"/> in MemoryOnly mode or on a child.
    /// </summary>
    public ILatticePersistenceProvider? PersistenceProvider { get; init; }

    /// <summary>
    /// Address at which a master accepts its children. Optional: a master without it has no
    /// children and serves only its own process. Not allowed for a child.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An address has the scheme <c>lattice</c>, a host and a TCP port, and nothing else:
    /// <c>lattice://host:7400</c>. <see cref="Validate"/> refuses an address with another scheme,
    /// without a host or a port, or with a path with <see cref="LatticeErrorEnum.InvalidConfiguration"/>.
    /// The master listens over TCP at one IP address, or at every address of its machine that a
    /// name resolves to, all with one port. <c>0.0.0.0</c> is every IPv4 address of the machine and
    /// <c>[::]</c> every address, IPv4 and IPv6. Port 0 lets the system choose a free port.
    /// The open master reports the host as it was given, with the port, in
    /// <see cref="ILatticeDatabase.ListenUri"/>, and that is the address its children connect to.
    /// <c>0.0.0.0</c> and <c>[::]</c> name no machine: give the children the name or an address of
    /// the master's machine instead, with the reported port.
    /// </para>
    /// <para>
    /// An address the name resolves to and this machine does not have is left out. If the machine
    /// has none of them, or the master cannot listen at one it has, because the port is already in
    /// use there for example, the open fails with <see cref="LatticeErrorEnum.InvalidConfiguration"/>.
    /// The message names the address and gives the reason the system reports, and the instance is
    /// closed. A name the system cannot resolve fails the open with the same code. A name not
    /// resolved within <see cref="OpenTimeout"/> fails it with
    /// <see cref="LatticeErrorEnum.Unavailable"/>.
    /// </para>
    /// <para>
    /// The engine does not authenticate peers. Anyone who can reach this address can load
    /// the whole database and submit writes. Restrict access to the nodes of this database.
    /// A name, <c>0.0.0.0</c> and <c>[::]</c> open the port at every address they stand for, a
    /// public one included, and the machine's own host name can stand for all of its addresses.
    /// One IP address opens it there alone.
    /// <see cref="DatabaseName"/> keeps a child from loading another database through a wrong
    /// address; it is no protection against a peer that lies.
    /// </para>
    /// </remarks>
    public Uri? ListenUri { get; init; }

    /// <summary>
    /// Address of the master: the address the open master reports in
    /// <see cref="ILatticeDatabase.ListenUri"/>. Required for a child and not allowed for a master.
    /// </summary>
    /// <remarks>
    /// It has the form of <see cref="ListenUri"/>, with the port at which the master listens: the
    /// master's own <see cref="ListenUri"/>, unless that names port 0 or the host <c>0.0.0.0</c> or
    /// <c>[::]</c>. <see cref="Validate"/>
    /// refuses another form, and port 0, with <see cref="LatticeErrorEnum.InvalidConfiguration"/>.
    /// The child connects to its master at this address over TCP, loads the whole database, as
    /// <see cref="ILatticeDatabase.OpenAsync"/> says, and then follows the writes of the master.
    /// The child trusts this endpoint. Protect the address, name resolution and network path.
    /// The engine provides no peer authentication or TLS. <see cref="DatabaseName"/> keeps a child
    /// from loading another database through a wrong address; it is no protection against a peer
    /// that lies.
    /// </remarks>
    public Uri? MasterUri { get; init; }

    /// <summary>
    /// A Durable master has this long to open, including loading its saved base, journal replay and
    /// cleanup after failure. Expiry fails the open with <see cref="LatticeErrorEnum.Unavailable"/>.
    /// Normal shutdown gives the session a fresh budget of the same length. A MemoryOnly master has it
    /// to look up the host name of its <see cref="ListenUri"/>, and fails its open in the same way.
    /// A child has this long while opening to reach the master and be accepted by it, and afterwards,
    /// while it loads, to receive the next byte of the database: the load ends when the child waits
    /// this long and no byte arrives. A load that keeps arriving is not ended by this timeout, however
    /// slowly or long it arrives; the cancellation token of the open call bounds the whole open. The
    /// master sets no time for the whole load either: it limits how much is written meanwhile, as the
    /// remarks say. Time the child spends on what it has received is not part of the wait, and a byte
    /// has arrived once it reaches the child's machine, even when the child is too busy to read it in
    /// time. 30 seconds by default; finite and positive. A child that waits for a turn to load starts
    /// this time again each time a turn frees (<see cref="ConcurrentChildLoadLimit"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// While the master cannot be reached, the child keeps trying until the time is up, so a child
    /// may be started before its master. When the master cannot be reached, or no byte arrives
    /// from it while the child waits, for this time, the open fails with
    /// <see cref="LatticeErrorEnum.Unavailable"/> and the instance is closed. A failure that
    /// another attempt cannot mend ends the open at once with
    /// <see cref="LatticeErrorEnum.Unavailable"/>, without waiting for the time: the master
    /// refuses the child, what the master sent is not valid, or the <see cref="MemoryLimit"/> of
    /// the child cannot hold the database. The message names the reason. A master with another
    /// <see cref="DatabaseName"/> ends the open at once as well, with
    /// <see cref="LatticeErrorEnum.InvalidConfiguration"/>, and so does a Durable store created under
    /// another name.
    /// </para>
    /// <para>
    /// On a child, raise it for a slow or distant network, or when children that start together
    /// wait longer than this for a turn to load. A child whose master is gone then takes as long to
    /// fail its open.
    /// </para>
    /// <para>
    /// The whole load may take longer than this, however long, also while the application writes. What is
    /// written meanwhile has to fit within the <see cref="PendingDeliveryByteLimit"/> of the master.
    /// </para>
    /// <para>
    /// On a Durable master it bounds what the open waits for from the store. Work of the engine itself,
    /// the building of the indexes above all, is finished first, so the open of a large database can end
    /// a little later.
    /// </para>
    /// <para>
    /// <see cref="Validate"/> refuses zero, a negative value, <see cref="Timeout.InfiniteTimeSpan"/>
    /// and a value of more than one day, for a master as for a child.
    /// </para>
    /// </remarks>
    public TimeSpan OpenTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long one provider attempt of an open Durable master may go without progress. The
    /// default is five seconds. Increase it if storage regularly takes longer to confirm a commit.
    /// This also extends the wait to discover a failure. MemoryOnly uses no such wait.
    /// </summary>
    /// <remarks>
    /// An attempt ends once this long passes without progress. Only a large commit or save of the base
    /// reports progress, while the store keeps taking it, and may take longer in all; the provider's
    /// documentation says from which size. The master does not wait longer for a commit or a save of the
    /// base whose call to the store has not returned by then; what it was sent from stays in memory until
    /// it returns. When the provider is certain that nothing committed, the write reports
    /// <see cref="LatticeErrorEnum.Unavailable"/> and the master stays Ready. When the commit may have
    /// committed, as one that timed out, or the master lost its connection to the store, the master
    /// waits for the store within <see cref="PersistenceRecoveryTimeout"/> before it reports the
    /// outcome. The master sets this deadline independently of caller cancellation.
    /// For status lookup it includes queue time and expiry of the deadline gives
    /// <see cref="LatticeOperationStateEnum.Unknown"/>.
    /// <see cref="Validate"/> requires a positive value of at most one day.
    /// </remarks>
    public TimeSpan PersistenceAttemptTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long the writes of a Durable master wait for its store after the master lost the connection
    /// to it, or after a commit whose outcome it does not know. The default is 30 seconds. A master
    /// that could not reach its store in this time stops; one whose store answers and does not confirm
    /// goes on. MemoryOnly has no store to wait for.
    /// </summary>
    /// <remarks>
    /// <para>
    /// While the master waits, it stays Ready: reads go on and new writes wait in its queue. It
    /// tries to take the leadership of the store back, and goes on only if no other master has
    /// taken the store in the meantime. A commit whose outcome it did not know is then settled by
    /// its operation ID: a commit that reached the store is published, one that did not is sent
    /// again. When the store comes back in time, the waiting writes complete as usual, only later.
    /// </para>
    /// <para>
    /// The wait begins when the first attempt that failed ends: when the connection fails, or
    /// <see cref="PersistenceAttemptTimeout"/> after the last progress of a call that does not return. So a
    /// write has its outcome within about 35 seconds by default, or 40 when the master sent it again just
    /// before the wait ended. A master whose store gives no answer goes on answering reads until it is
    /// Faulted, and <see cref="LeadershipCheckInterval"/> says how long that can take. If another master has
    /// taken the store meanwhile, its answers can be old.
    /// </para>
    /// <para>
    /// One deadline bounds one wait, and a failed attempt does not extend it: once it has passed the
    /// master sends none of the writes that waited. A commit it began to send again before then goes on
    /// while the store keeps taking it, as <see cref="PersistenceAttemptTimeout"/> says; one it had yet
    /// to send reports <see cref="LatticeErrorEnum.Unavailable"/>, and the master stays Ready.
    /// </para>
    /// <para>
    /// When the deadline passes, a write whose commit may have reached the store reports
    /// <see cref="LatticeErrorEnum.IndeterminateOutcome"/>, and every other waiting write reports
    /// <see cref="LatticeErrorEnum.Unavailable"/> and never runs later. What becomes of the master
    /// depends on the store:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// The store could not be reached. The master becomes
    /// <see cref="LatticeDatabaseStateEnum.Faulted"/>. Reopen the database once the store is back, and
    /// check the writes in doubt with <see cref="ILatticeDatabase.GetOperationStatusAsync"/>. The same
    /// happens at once, without the wait, when another master has taken the store.
    /// </description></item>
    /// <item><description>
    /// The store answered in that time and does not confirm, as PostgreSQL while a synchronous standby
    /// that it waits for is away. The master stays <see cref="LatticeDatabaseStateEnum.Ready"/> with the
    /// reason <see cref="LatticeStatusReasonEnum.StoreNotConfirming"/> and serves reads. It goes on
    /// asking, and a new write waits for at most this and one <see cref="PersistenceAttemptTimeout"/>.
    /// It becomes Faulted when the store then gives no answer for this long.
    /// Once the store confirms, the master publishes each write in doubt that the store holds, drops the
    /// others and goes on by itself. It never sends a write again whose caller got an answer. Until then
    /// the status of a write in doubt is <see cref="LatticeOperationStateEnum.Unknown"/>.
    /// </description></item>
    /// </list>
    /// <para>
    /// A waiting write whose group was not handed to the store yet ends at once when its caller
    /// cancels it, and never runs later. Once its group is with the store, the write waits for
    /// the outcome of the group even when its caller cancels it.
    /// </para>
    /// <para>
    /// A child waits for the answer of its master no longer than its own <see cref="SlowPeerTimeout"/>.
    /// Give that more time than this and twice <see cref="PersistenceAttemptTimeout"/> together, 40 seconds by
    /// default, if a child is to pass on the answer of its master instead of disconnecting: for example 45 seconds.
    /// </para>
    /// <para>
    /// Raise it to ride out longer interruptions of the store, such as a failover of PostgreSQL,
    /// at the cost of callers that wait that long for an answer and of the memory the waiting
    /// writes hold. Lower it to fail sooner. <see cref="Validate"/> requires a positive value of
    /// at most one day.
    /// </para>
    /// </remarks>
    public TimeSpan PersistenceRecoveryTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How often a Durable master confirms that it still leads its store when nothing else
    /// tells it. The default is five seconds. MemoryOnly leads no store.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every commit already proves the leadership of the master, so the check matters for a master
    /// that nobody writes to. If the session that holds the leadership has ended, for example
    /// because an administrator ended it or the network dropped it, the master notices within this
    /// interval and then waits for its store as <see cref="PersistenceRecoveryTimeout"/> says. While
    /// the store answers and does not confirm, the master asks it again at each interval. A
    /// master that another master replaced becomes <see cref="LatticeDatabaseStateEnum.Faulted"/>
    /// and stops answering, even while nobody writes to it: at the next check if it reaches the store,
    /// and by default within about 40 seconds of the last answer of the store if it does not, or about
    /// 45 if the store was waiting for a synchronous standby then. No master ever commits a write after
    /// another master took its store, whatever this interval.
    /// </para>
    /// <para>
    /// Lower it to notice sooner, at the cost of one small query to the store per interval.
    /// <see cref="Validate"/> requires a positive value of at most one day.
    /// </para>
    /// </remarks>
    public TimeSpan LeadershipCheckInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How many bytes of journal a Durable master lets accumulate after its saved base
    /// before it starts a checkpoint. The default is 64 MiB. MemoryOnly saves no base.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A checkpoint runs in the background and saves the entities changed since the last
    /// one, so that a reopen loads the saved base and replays only the journal after it.
    /// Writes go on while it runs. A checkpoint starts when either this size or
    /// <see cref="CheckpointAge"/> is reached, whichever comes first. It spreads its saves over
    /// nine tenths of the interval these two settings give the next one, pausing between saves
    /// only while it is ahead of that schedule; behind it, it saves at full speed.
    /// </para>
    /// <para>
    /// Lower it to shorten the replay at reopen after bursts of writes, at the cost of more
    /// frequent checkpoints. <see cref="Validate"/> requires a positive value.
    /// </para>
    /// </remarks>
    public long CheckpointJournalBytes { get; init; } = 64 * 1024 * 1024;

    /// <summary>
    /// How old the oldest change missing from the saved base of a Durable master may become
    /// before a checkpoint starts. The default is five seconds.
    /// </summary>
    /// <remarks>
    /// Lower it to keep the base closer to the journal, raise it to save a frequently
    /// changed entity less often. A reopen counts the journal it replays as due at once.
    /// <see cref="Validate"/> requires a positive value of at most one day.
    /// </remarks>
    public TimeSpan CheckpointAge { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How many bytes of changes a listening master keeps for a child in addition to
    /// its single largest pending transaction. With <see langword="null"/> (the default),
    /// opening the master selects the smaller of 32 MiB and one fifth of the effective
    /// <see cref="MemoryLimit"/>, rounded down to whole bytes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A change stays pending from publication until the child confirms it has applied it,
    /// including changes published while the child loads. Count each encoded transaction
    /// with its header, excluding network framing. All children share one history.
    /// A single large transaction can always be delivered regardless of this limit.
    /// </para>
    /// <para>
    /// Raise the limit to let a child catch up after a burst of writes at the cost of
    /// retaining more memory. When a child exceeds the limit, the master disconnects it and
    /// keeps nothing more for it. The child still serves local reads that may be stale, and
    /// reports <see cref="LatticeStatusReasonEnum.ReloadRequired"/> once its master has told it. It
    /// then loads the database again by itself. The time limit in <see cref="SlowPeerTimeout"/>
    /// applies too, but not while a child loads: what is kept for it then has only this limit.
    /// </para>
    /// <para>
    /// If you raise the limit far, a child can have that much to receive and apply when it becomes ready.
    /// It has to manage that within the <see cref="SlowPeerTimeout"/> of the master, or it is disconnected
    /// and may have to load again: 1 GiB in 30 seconds takes about 300 Mbit/s. If your network is slower
    /// than that, but still carries more than your application writes, raise <see cref="SlowPeerTimeout"/>
    /// on the master too.
    /// </para>
    /// <para>
    /// A child that lost its connection keeps its place within the same two limits, so it can go on
    /// from its position when it is back.
    /// </para>
    /// <para>
    /// <see cref="Validate"/> rejects a nonpositive value with
    /// <see cref="LatticeErrorEnum.InvalidConfiguration"/> on either role.
    /// </para>
    /// </remarks>
    public long? PendingDeliveryByteLimit { get; init; }

    /// <summary>
    /// How long a child allows for a write through it, and how long a listening master
    /// allows for delivery to a child. Each uses its own setting, 30 seconds by default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A child gives each write, including a whole batch, one interval from queuing
    /// through validation of the master's reply. Time in line, all sends and execution
    /// on the master count. Progress and other traffic never extend it. At the deadline
    /// the child removes an unsent queued write with <see cref="LatticeErrorEnum.Unavailable"/>.
    /// If the sender already took the write, the child disconnects. Notification may come later.
    /// The time a write has left travels with it: a master that has to wait for memory or for
    /// room to record the outcome stops waiting at half of that time and replies
    /// <see cref="LatticeErrorEnum.Unavailable"/>. The write was not executed, and the child
    /// stays connected.
    /// Status lookups have the same deadline and disconnect rule. A timed-out lookup
    /// returns <see cref="LatticeOperationStateEnum.Unknown"/>. Check outstanding writes
    /// on the master or another connected child.
    /// </para>
    /// <para>
    /// A refusal validated in time stands even if sending the rest of the request times out.
    /// Without a definitive answer, possible delivery means
    /// <see cref="LatticeErrorEnum.IndeterminateOutcome"/>. Check the outcome before trying
    /// again. A confirmed commit has a separate wait for local application under
    /// <see cref="SynchronizationTimeout"/>. Allow more time here if large writes routinely
    /// need it. A longer interval also delays detecting a stalled write.
    /// </para>
    /// <para>
    /// Advisory lock disposal also uses this limit. See <see cref="ILatticeLockHandle"/>
    /// for the distinction between ending the caller's wait and allowing the next grant.
    /// </para>
    /// <para>
    /// The master disconnects a child that leaves a change unconfirmed or a send
    /// stalled for this long. The first interval starts at publication of the oldest
    /// unconfirmed change. The second runs while a send makes no progress.
    /// Sending more bytes only restarts the second interval. This also applies
    /// to a stalled heartbeat send. When it closes or becomes Faulted, the master gives
    /// all connections together this long to finish before resetting those that remain.
    /// A master stops reading a child's requests while one of them waits for memory, or
    /// waits behind a delete whose reply the master has no memory for. It gives up the
    /// waiting request after half of this time at most. The time in which the master does
    /// not read a child is left out of the age of the oldest change that child has not
    /// confirmed; only <see cref="PendingDeliveryByteLimit"/> bounds what is kept for it meanwhile.
    /// The master also stops reading while it has no memory for a reply the child
    /// has not taken yet. Once its sends have waited for the child for this long in total
    /// during such pauses, it disconnects the child; time without such a wait is
    /// subtracted from that total.
    /// </para>
    /// <para>
    /// A child that sends nothing is given up after <see cref="PeerSilenceTimeout"/>, or after this
    /// time if it leaves a change unconfirmed, whichever comes first.
    /// </para>
    /// <para>
    /// A child that loads the database can confirm no change before it is ready, so until then no change
    /// is too old for it, however long the load takes. <see cref="PendingDeliveryByteLimit"/> bounds what
    /// is kept for it, and the master still gives it up when it takes no data or falls silent. Once it is
    /// ready, it has this time to confirm everything that was published meanwhile.
    /// </para>
    /// <para>
    /// A child introduces itself to its master as soon as it is connected. The master disconnects
    /// a new connection that has not done so within a third of this time, 10 seconds by default.
    /// </para>
    /// <para>
    /// Allow more time if children regularly need longer to apply a large write, or to receive and
    /// apply what was kept for them while they loaded. This can delay shutdown and keep changes in
    /// memory longer. The byte limit in <see cref="PendingDeliveryByteLimit"/> still applies.
    /// </para>
    /// <para>
    /// The master keeps the changes of a child that lost its connection for this long too, counted
    /// from the oldest change the child lacks, or from the loss while nobody writes. A child that
    /// is back within that time resumes from its position; a later one can need the whole database
    /// again, which it loads by itself (<see cref="LatticeStatusReasonEnum.ReloadRequired"/>). A
    /// child that was closed leaves nothing behind.
    /// </para>
    /// <para>
    /// A write through a child needs the window of its ID to hold the sum of three times: two
    /// minutes, for which a child gives new IDs of one generation; the master's value, how far
    /// behind its master the stream of a child can be; and the child's value, how long its write
    /// can take to reach the master. Keep that sum within the master's
    /// <see cref="OperationRetention"/>: three minutes against fifteen with the defaults. Raise
    /// <see cref="OperationRetention"/> when the two values together are longer than the 13 minutes
    /// that its default leaves them. Beyond it, a write through a child can reach the master after
    /// the window of its ID has ended; it is then refused with
    /// <see cref="LatticeErrorEnum.OperationExpired"/> and never executed.
    /// </para>
    /// <para>
    /// <see cref="Validate"/> rejects a value outside the range from one tick through
    /// one day with <see cref="LatticeErrorEnum.InvalidConfiguration"/> on either role.
    /// </para>
    /// </remarks>
    public TimeSpan SlowPeerTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How many children a listening master loads at once. The default is 10. A child beyond
    /// the limit waits for a turn before its load starts. Only a listening master uses this
    /// setting.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Turns are given in the order the handshakes of the children arrived. A waiting child gets no
    /// reply to its handshake until its turn. Meanwhile the master keeps no change history for it
    /// and holds only a few hundred bytes of buffers for its connection, which
    /// <see cref="MemoryLimit"/> does not count. Each time a turn frees, the master tells every
    /// child that still waits, and that child's <see cref="OpenTimeout"/> starts again.
    /// </para>
    /// <para>
    /// A child whose turn has come first reserves the memory of its load. When the master cannot
    /// hold it yet, the child keeps its turn and waits until memory is released; the children
    /// behind it keep waiting for a turn, and the loads already running go on. This wait sends
    /// the child nothing, so its own <see cref="OpenTimeout"/> keeps running. A load that needs
    /// more memory for a large entity waits in the same way.
    /// </para>
    /// <para>
    /// A child beyond the limit waits for a turn; if no turn frees within its own
    /// <see cref="OpenTimeout"/> or the master's, its open fails with
    /// <see cref="LatticeErrorEnum.Unavailable"/>. A child that loads the database again does not fail
    /// then: it tries again after a pause. Raise <see cref="OpenTimeout"/> on the master and
    /// the child, or the limit at the cost of memory and read latency on the master while the
    /// children load. The master ends a connection that waits for a turn when no turn frees
    /// within the master's own <see cref="OpenTimeout"/>, which starts again at each freed turn,
    /// and a connection that waits for the memory of its load when the master's
    /// <see cref="OpenTimeout"/> has passed since its turn came, or during its load since that wait
    /// began.
    /// </para>
    /// <para>
    /// <see cref="Validate"/> refuses zero and a negative value with
    /// <see cref="LatticeErrorEnum.InvalidConfiguration"/> on either role. There is no upper bound.
    /// </para>
    /// </remarks>
    public int ConcurrentChildLoadLimit { get; init; } = 10;

    /// <summary>
    /// How long a child pauses before its first repeated attempt to reach its master. Each further
    /// pause is twice as long as the one before, up to <see cref="LongestReconnectPause"/>. The
    /// default is 100 milliseconds. Only a child uses this setting.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A ready child that loses its master connects again by itself, and goes on from the position it
    /// has applied while the master still holds what it lacks. The first attempt comes at once; the
    /// pauses lie between the attempts after it. A connection that is lost again soon counts as a
    /// failed attempt: the next one comes after the next pause. The attempts begin again at once,
    /// and the pauses with this value, only after a connection that lasted for at least
    /// <see cref="LongestReconnectPause"/> and over which the child had caught up with its master.
    /// So a master that accepts connections and fails each time is not asked without a pause. The
    /// child tries until it is closed, however long that takes.
    /// </para>
    /// <para>
    /// An opening child pauses in the same way, and its open fails when <see cref="OpenTimeout"/>
    /// has passed.
    /// </para>
    /// <para>
    /// The default suits a master that restarts or a network that fails for a moment. A shorter
    /// pause finds the master sooner, and costs it more attempts from every child while it starts.
    /// Lengthen it if many children together burden a master that is starting.
    /// </para>
    /// <para>
    /// <see cref="Validate"/> and opening refuse a value below one millisecond, above one day or
    /// above <see cref="LongestReconnectPause"/> with
    /// <see cref="LatticeErrorEnum.InvalidConfiguration"/> on either role.
    /// </para>
    /// </remarks>
    public TimeSpan ShortestReconnectPause { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// The longest pause of a child between two attempts to reach its master: the pauses double
    /// from <see cref="ShortestReconnectPause"/> to this value and then stay there. The default is
    /// 5 seconds. Only a child uses this setting.
    /// </summary>
    /// <remarks>
    /// <para>
    /// After a long outage a child usually finds its master within about this time. If an attempt was
    /// waiting for an answer when the network came back, it can take up to <see cref="OpenTimeout"/>
    /// longer. A shorter value brings the children back sooner, and costs an attempt of every child
    /// each time while the master is away. Lengthen it if many children together burden a master that
    /// is starting, but keep it well below the master's <see cref="SlowPeerTimeout"/>: a child that
    /// comes back later than that loads the whole database again if anything was written.
    /// </para>
    /// <para>
    /// It is also how long a connection has to last before the attempts after its loss begin again
    /// at once (<see cref="ShortestReconnectPause"/>).
    /// </para>
    /// <para>
    /// Once it has been ready, a child pauses for this long from the first time when an earlier
    /// attempt would not help: when its master refuses it
    /// (<see cref="LatticeStatusReasonEnum.MasterRefused"/>) or has another schema
    /// (<see cref="LatticeStatusReasonEnum.SchemaChanged"/>).
    /// </para>
    /// <para>
    /// <see cref="Validate"/> and opening refuse a value below one millisecond, above one day or
    /// below <see cref="ShortestReconnectPause"/> with
    /// <see cref="LatticeErrorEnum.InvalidConfiguration"/> on either role. Equal values give pauses
    /// of one length.
    /// </para>
    /// </remarks>
    public TimeSpan LongestReconnectPause { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// For how long a child that loads the database again lets its reads wait, counted once for the
    /// whole load and not for each read. The default is two seconds. Zero refuses such a read at once.
    /// Only a child uses this setting.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A child whose master no longer holds the changes it lacks loads the whole database again by
    /// itself. It serves its old data until the first of the new data arrives, and then nothing until
    /// the load has ended: a child never holds two copies of the database. A read by key, a view, a
    /// search or an enumeration that begins in between waits, and answers from the new data. When this
    /// time has passed first, it fails with <see cref="LatticeErrorEnum.Unavailable"/>.
    /// </para>
    /// <para>
    /// The time is that of the whole reload, and not of each read. It begins when the child stops
    /// serving its old data. Once it is up, every read that waits fails, and every read that comes later
    /// fails at once, until the child serves the new data. When the child loses its master during the
    /// load and begins the load again, the time goes on. The next reload has a time of its own. The wait
    /// is not part of <see cref="ReadTimeLimit"/>.
    /// </para>
    /// <para>
    /// Writes and lock requests do not wait: they report <see cref="LatticeErrorEnum.Unavailable"/> at
    /// once and were not executed. An enumeration or a search that began before the load does not wait
    /// either: its next step reports <see cref="LatticeErrorEnum.Unavailable"/>, because the data it
    /// was reading has gone. Begin it again.
    /// </para>
    /// <para>
    /// A read that waits blocks its thread. In a web application the waiting reads can soon hold every
    /// thread, and requests that need no database then get no answer either, a health check among them.
    /// The value is therefore how long the whole application may stand still. With the default, a health
    /// check that gives up after one second can miss once, so it should not act on a single miss. If you
    /// cannot accept this, set a smaller value or zero.
    /// </para>
    /// <para>
    /// Raise the value only if your database usually needs a little longer than this to load, and you
    /// accept that the application stands still for that time. If the load takes longer still, the
    /// application has stood still for nothing: its reads fail all the same. Use zero when another node
    /// can answer instead, for example behind a load balancer: the application learns at once that this
    /// node cannot. A background worker can wait for the position it needs with
    /// <see cref="ILatticeDatabase.WaitForPositionAsync"/> before it reads, which holds no thread.
    /// </para>
    /// <para>
    /// Keep the value well below both timeouts of the master, its <see cref="PeerSilenceTimeout"/> and its
    /// <see cref="SlowPeerTimeout"/>: reads that hold every thread hold back the load and its heartbeats too,
    /// and the master can then give the child up, so that it loads again and again.
    /// </para>
    /// <para>
    /// <see cref="Validate"/> and opening refuse a negative value and one above one day with
    /// <see cref="LatticeErrorEnum.InvalidConfiguration"/> on either role.
    /// </para>
    /// </remarks>
    public TimeSpan ReloadReadTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long this instance waits for the next byte from the node at the other end of a
    /// replication connection before it treats that node as lost: a child for its master, a master
    /// for each child. <see langword="null"/>, the default: 30 seconds on a master and 20 seconds
    /// on a child.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each instance uses its own value and tells the other end when it connects how often to give
    /// a sign of life: a node that has sent nothing for one third of the value, rounded down to
    /// whole milliseconds, sends a heartbeat. The values of a master and its children therefore
    /// need not agree. Every byte that arrives starts the wait again, even in the middle of a
    /// message. A byte has arrived once it reaches this machine, even when this instance is too busy
    /// to read it. Time in which this instance does not read, because it applies changes or waits
    /// for memory, is not part of the wait. A heartbeat does not extend the time a child has to confirm a
    /// change or a write under <see cref="SlowPeerTimeout"/>, nor a wait under
    /// <see cref="SynchronizationTimeout"/>.
    /// </para>
    /// <para>
    /// A child waits in this way once it is ready; its load uses <see cref="OpenTimeout"/>. A master begins
    /// once it has sent the last of the data that a child loads, and the child gives signs of life from
    /// then on while it builds its indexes. Up to several MiB of that data can still be on their way at
    /// that moment and have to arrive within this time. Raise it on a master whose children load over a
    /// path slower than about 1 Mbit/s.
    /// </para>
    /// <para>
    /// When the time has passed, a child disconnects with
    /// <see cref="LatticeStatusReasonEnum.MasterTimeout"/>. Local reads remain available at the last
    /// applied position and can be stale, and the child connects again by itself
    /// (<see cref="ShortestReconnectPause"/>).
    /// </para>
    /// <para>
    /// A master ends the connection of the child. The waiting lock requests of that child are
    /// removed from the queue, and its locks go to the next callers once every write the master
    /// had accepted from it has taken effect or failed for good. A child that still runs learns of
    /// the loss through <see cref="ILatticeLockHandle.LockLostToken"/>: one that was frozen after it
    /// runs again, one that is cut off from the network after its own value. Until then another
    /// caller can hold the same lock.
    /// </para>
    /// <para>
    /// A child notices sooner than its master by default, so that a child that is cut off from the
    /// network usually learns that it has lost its locks before another caller gets them. Keep the
    /// value of a child at two thirds of its master's, or below, when you set them. A child that is
    /// frozen, or busy with a large change, can still learn of it later.
    /// </para>
    /// <para>
    /// Shorten the value so that the lock of a dead child reaches the next caller sooner, on the
    /// master and on its children alike: a child that is cut off works on under its lock until its
    /// own value has passed. Lengthen it for machines or networks that pause, such as a virtual
    /// machine that is moved, on the node that waits, and raise <see cref="SlowPeerTimeout"/> there
    /// as well, which ends the connection too while writes go on. The last byte can be a third of
    /// this value old when a pause begins, so only a pause of less than two thirds is usually
    /// harmless. Scheduling can delay detection. Values far below a second leave no room for the
    /// timers of the system and disconnect healthy nodes.
    /// </para>
    /// <para>
    /// <see cref="Validate"/> and opening reject values below three milliseconds
    /// or above one day with <see cref="LatticeErrorEnum.InvalidConfiguration"/>
    /// on either role.
    /// </para>
    /// </remarks>
    public TimeSpan? PeerSilenceTimeout { get; init; }

    // The PeerSilenceTimeout in force. The default of a child is two thirds of a master's, so that a child that is cut
    // off learns of its loss no later than its locks go on (docs/design/milestone-1-engine-contract.md, "A child that is
    // cut off and runs on").
    internal TimeSpan PeerSilenceTimeoutInForce =>
        PeerSilenceTimeout ?? TimeSpan.FromSeconds(Role == LatticeRoleEnum.Child ? 20 : 30);

    /// <summary>
    /// How long an operation may wait for this instance to reach a position: the position given
    /// to <see cref="ILatticeDatabase.WaitForPositionAsync"/> without a timeout of its own, or, on
    /// a child, the position of a write it has just submitted. The wait is always finite.
    /// The default is 10 seconds. This wait is separate from the time allowed for a
    /// forwarded write under <see cref="SlowPeerTimeout"/>.
    /// </summary>
    /// <remarks>
    /// This value does not travel with a write through a child: the master orders the write by
    /// what it has itself. On a child that has lost its master the wait goes on, because the child
    /// connects again by itself and can reach the position in time. The wait of a write through a
    /// child that has faulted after its master committed the write ends at once.
    /// </remarks>
    public TimeSpan SynchronizationTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a lock request without an explicit timeout may wait for other
    /// holders and earlier waiters at the master. The default is 30 seconds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Increase this when other callers routinely hold the same name longer.
    /// TryAcquire without a timeout never queues. This setting does not limit the
    /// lifetime of a held lock, network delays or a child's wait for replication.
    /// </para>
    /// <para>
    /// The lock of a child that died or froze is handed on only once the master has given that
    /// child up, after the master's <see cref="PeerSilenceTimeout"/>. Both are 30 seconds by default,
    /// so a caller that was already waiting can give up before it would get the lock. If callers
    /// should outlast a dead child, raise this value, or shorten that one on the master and its
    /// children.
    /// </para>
    /// <para>
    /// <see cref="Validate"/> requires one tick through one day on either role.
    /// </para>
    /// </remarks>
    public TimeSpan LockAcquisitionTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long the master keeps the outcome available for lookup or safe repeat,
    /// starting at first admission. The default is 15 minutes. Repeats never extend it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A new ID is admitted until this window has ended, also when its write reaches the master
    /// late. The window counts from the start of the ID's generation, a minute the master issued:
    /// up to two minutes before the ID was made, more on a child that is behind its master and in the
    /// two cases below. A write that has been admitted is never refused as expired before its outcome,
    /// however long it waits. Except in those two cases, a write through a child is admitted within its
    /// deadlines while the sum of the child's <see cref="SlowPeerTimeout"/>, the master's and two minutes
    /// stays within this window, as <see cref="SlowPeerTimeout"/> explains; raise this window when the
    /// sum no longer fits. Beyond it, a write that reaches the master after the window of its ID is
    /// refused with <see cref="LatticeErrorEnum.OperationExpired"/> and never executed.
    /// </para>
    /// <para>
    /// The same can happen to a write through a child that has only just become ready, when it built its
    /// indexes for longer than about 12 minutes with the defaults: until it has caught up, its new IDs are
    /// as old as the data it loaded, also that of a write submitted again at once. Submit the write as a
    /// new one after a short pause, or on the master. Raise this window well above that time if such
    /// builds are usual.
    /// </para>
    /// <para>
    /// It can also happen to a new write through a child after the store of its master did not confirm
    /// (<see cref="LatticeStatusReasonEnum.StoreNotConfirming"/>) for about as long as this window or
    /// longer, as while a synchronous standby of PostgreSQL is away: the master could issue no generation
    /// meanwhile, so the child has one that is over. Submit the write as a new one after a short pause.
    /// Raising this window well above the length of such an absence, up to its limit of one day, avoids it.
    /// </para>
    /// <para>
    /// Extend this window when a caller needs more time to recover a lost reply. A longer
    /// window keeps more receipts in the master's <see cref="MemoryLimit"/> in MemoryOnly
    /// mode. Closing that master ends recovery. Durable receipts survive reopening with
    /// their original expiry, even if the configured window changes. Only the master's
    /// setting governs retention.
    /// <see cref="Validate"/> accepts one tick through one day on either role.
    /// </para>
    /// </remarks>
    public TimeSpan OperationRetention { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How long the master waits for room to start a durable write, for a matching attempt to
    /// finish or for space to retain a single delete's outcome when memory is full.
    /// The default is 20 minutes.
    /// </summary>
    /// <remarks>
    /// Allow more time if a longer <see cref="OperationRetention"/> delays release of the
    /// last receipt slot, or to ride out a longer burst of writes; callers then wait that long to
    /// learn that the master is full. On timeout, a write that could not start reports
    /// <see cref="LatticeErrorEnum.Unavailable"/>; a new write has no ID then and never executed, so
    /// submit it again as a new write. A repeat still waiting for the original
    /// attempt reports <see cref="LatticeErrorEnum.IndeterminateOutcome"/> and leaves it
    /// running. Transport and synchronization deadlines remain independent.
    /// <see cref="Validate"/> accepts one tick through one day on either role.
    /// </remarks>
    public TimeSpan OperationAdmissionTimeout { get; init; } = TimeSpan.FromMinutes(20);

    /// <summary>
    /// Optional callback to save the operation ID of a new write before the write can execute.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Runs once on the calling node for each new write or whole batch, outside engine
    /// locks, before the write can execute. On a child it runs as soon as the write is submitted,
    /// before the write is sent to the master, so a refusal that follows carries the ID. On a
    /// master, a write that first waits for room to start, on a Durable master that has as many
    /// writes under way as it takes at once or a delete when memory is full, gets its ID and runs
    /// the callback once it has that room. A write refused before then has no ID: the
    /// <see cref="LatticeException.OperationId"/> of its exception is <see langword="null"/>, it
    /// never runs the callback and never executes, so a caller that saved no ID resubmits it
    /// safely as a new write. Explicit repeats reuse the saved ID without invoking this callback.
    /// Concurrent calls may overlap. To recover after a caller restart, store the ID with the
    /// request it belongs to before returning. Lookup needs only the ID. Repeating a write also
    /// needs the original inputs.
    /// </para>
    /// <para>
    /// If it throws, the write fails through its returned task with that exception, unchanged, and
    /// has not executed, unless a repeat made inside the callback executed it on a MemoryOnly
    /// master. A repeat of the ID made from inside the callback executes as the write on a
    /// MemoryOnly master. On a Durable master it joins the write: if the callback then throws, the
    /// repeat fails with it, and a callback that waits for that repeat blocks until
    /// <see cref="OperationAdmissionTimeout"/>, because the repeat joins the write that waits for
    /// the callback; the repeat then reports <see cref="LatticeErrorEnum.IndeterminateOutcome"/>.
    /// Either way the write executes at most once. On a MemoryOnly master, a write whose callback
    /// runs past the window of its new ID (<see cref="OperationRetention"/>) is refused with
    /// <see cref="LatticeErrorEnum.OperationExpired"/> and never executes. On a Durable master, a
    /// callback that does not return keeps its write's slot and holds back the retirement of
    /// receipts while it runs.
    /// </para>
    /// </remarks>
    public Action<LatticeOperationId>? OperationSubmitting { get; init; }

    /// <summary>
    /// The temporary memory, in bytes, that one enumeration or one search through an index of
    /// this instance may use. <see langword="null"/>, the default: no limit.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It counts the temporary memory the engine holds for one enumeration: the identities it
    /// has returned, with the text of their keys, the candidates it took from the index, and
    /// its workspace. That memory grows with the pass. It does not count the copies the
    /// enumeration returns, so an entity larger than the limit is read, nor the memory of the
    /// stored entities and their indexes. The limit reserves nothing: it takes no memory of its
    /// own, and several enumerations use it at the same time, each for itself.
    /// </para>
    /// <para>
    /// For a search through an index it counts what the search holds: the identities it has
    /// returned or passed over, with the text of their keys, and the indexed values it stands
    /// after; and, for <see cref="ILatticeIndex{TEntity}.Find(IndexKey, LatticeFindOptions)"/> until it returns, its
    /// result, the list by its capacity and each entity, checked when it is added, by the bytes
    /// stored for it. Those are its stored lengths, not an account of the memory that holds them:
    /// the bytes of its root block and the encoded bytes of every value kept outside it, a value
    /// in chunks with 16 bytes for each chunk, and a text of
    /// <see cref="LatticeStringStorageEnum.Dictionary"/> storage by the bytes of its shared
    /// entry, once for each entity that refers to it. The lazy
    /// <see cref="ILatticeIndex{TEntity}.Find(IndexKey)"/> counts no entity it returned. An answer of one
    /// entity whose step saw the end of the search and that passed over no match is not counted,
    /// as a read by key is not; once the search remembers anything, an entity returned without
    /// seeing the end or a match passed over by Offset, everything the answer holds counts, the
    /// first entity included. <see cref="ILatticeIndex{TEntity}.Count(IndexKey)"/> is such a search without a
    /// result: only the identities it counted and the values it stands after count.
    /// </para>
    /// <para>
    /// A search by two or more different values of a set (<see cref="IndexKey.In{T}"/>), or with conditions
    /// (<see cref="ILatticeIndex{TEntity}.Condition"/>), remembers from its first step on, so everything
    /// its answer holds counts. The values of every such set, in the key and in the conditions, count too
    /// until it ends: 32 bytes for each value the set was given, and 24 for their array. A set whose values
    /// are all equal is one value and is not counted. A match of the key that a condition rejects
    /// counts nothing.
    /// </para>
    /// <para>
    /// An enumeration or a search that would exceed it fails with
    /// <see cref="LatticeErrorEnum.ReadLimitExceeded"/> and
    /// <see cref="LatticeLimitEnum.ReadMemory"/>, as <see cref="ILatticeSet{TEntity}.Enumerate"/>
    /// and <see cref="ILatticeIndex{TEntity}"/> state. Without a limit an enumeration or a search
    /// of any length runs to its end.
    /// </para>
    /// </remarks>
    public long? ReadMemoryLimit { get; init; }

    /// <summary>
    /// The time that one enumeration, or one search through an index, of this instance may spend
    /// inside the engine. <see langword="null"/>, the default: no limit.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It counts the time inside the steps of the enumeration, added up over the pass, a wait
    /// inside the engine included. It does not count a wait for a position, which
    /// <see cref="ILatticeDatabase.WaitForPositionAsync"/> bounds, nor the wait for a child that loads
    /// the database again, which <see cref="ReloadReadTimeout"/> bounds, nor the
    /// time between two steps: a caller that is slow between two entities does not use it up.
    /// The engine checks it at the points of a step where it can stop safely, so a step may
    /// end shortly after the limit is reached.
    /// </para>
    /// <para>
    /// An enumeration or a search that would exceed it fails with
    /// <see cref="LatticeErrorEnum.ReadLimitExceeded"/> and
    /// <see cref="LatticeLimitEnum.ReadTime"/>, as <see cref="ILatticeSet{TEntity}.Enumerate"/>
    /// states. Without a limit an enumeration or a search of any length runs to its end.
    /// </para>
    /// </remarks>
    public TimeSpan? ReadTimeLimit { get; init; }

    /// <summary>
    /// The memory budget of this instance, in bytes: the most memory the engine may hold for the
    /// database. <see langword="null"/>, the default: half of the memory the .NET runtime reports
    /// as available to the process, taken when the instance opens, and never less than 4 MiB.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The default is half of <see cref="GCMemoryInfo.TotalAvailableMemoryBytes"/> of
    /// <see cref="GC.GetGCMemoryInfo()"/>, read when the instance opens, and never less than
    /// 4 MiB, the smallest value the option accepts; the default is never refused. On a machine
    /// without limits that figure is its physical memory. In a container it is by default three quarters
    /// of the memory limit of the container. A heap hard limit configured for the garbage
    /// collector lowers it, although that setting limits the managed heap and says nothing about
    /// the memory the engine needs. The budget in force is fixed when the instance opens and does
    /// not follow later changes of the memory available.
    /// </para>
    /// <para>
    /// The default is per instance: each instance computes it from the memory of the whole
    /// process, so two instances that rely on it may together take all of that memory. Set the
    /// value explicitly when one process opens several instances, in production, and whenever
    /// the heap of the garbage collector is limited. A value above the physical memory is
    /// allowed, for an application that prefers its memory to be paged out rather than have
    /// writes refused.
    /// </para>
    /// <para>
    /// The budget counts the capacity the engine owns for storage, preparation, publication and
    /// active connections. This includes whole native segments and their reserve, root entry
    /// pages, both tables during index growth, shared text and the backing still held for readers.
    /// It covers native scratch while a read uses it. Application memory, managed enumeration
    /// workspace governed by <see cref="ReadMemoryLimit"/>, and the master's retained delivery
    /// history governed by <see cref="PendingDeliveryByteLimit"/> are outside this budget.
    /// Process memory also includes runtime overhead and
    /// managed memory awaiting collection.
    /// </para>
    /// <para>
    /// A write that the budget cannot hold is refused before it has any effect, with
    /// <see cref="LatticeErrorEnum.WriteRejected"/> and <see cref="LatticeLimitEnum.Memory"/>,
    /// and never runs later. Before it is refused it waits for the reads that still hold
    /// replaced memory and for the writes submitted before it, so it is refused only when the
    /// budget cannot hold it once they are done. A write waiting for its turn takes no new
    /// preparation reservation. A submitted batch's already-owned input stays charged while
    /// it waits. The number of waiting writes has no limit of its own.
    /// </para>
    /// <para>
    /// An index over the members of a collection takes memory for every member that comes or goes, and a
    /// batch takes it for all its entities at once: submit an import that is refused for memory in smaller
    /// batches. For a single delete, which is not refused for memory, the engine keeps a reserve inside the
    /// budget. It grows with the most members one entity has in an index, and the write that raises it may
    /// be refused itself. The reserve does not fall until the database is opened again, also when the
    /// entity is deleted, or when the write that raised the reserve was cancelled or failed. A write
    /// refused for memory does not raise it.
    /// </para>
    /// <para>
    /// Opening a database again can need more memory than writing its data did. The open builds the indexes one
    /// after another and sorts the entries of each beside the data: at least 24 bytes for each entity, or for
    /// each member in an index over a collection. Raise the limit when a database that has filled it does not
    /// open.
    /// </para>
    /// <para>
    /// A value set smaller than 4 MiB (4,194,304 bytes) is refused by <see cref="Validate"/>.
    /// A standard native segment takes 4 MiB before its managed backing is counted.
    /// A budget of exactly 4 MiB therefore cannot fund a standard segment and its backing.
    /// </para>
    /// <para>
    /// If the budget cannot hold a child's initial state, its open fails with
    /// <see cref="LatticeErrorEnum.Unavailable"/>. A ready child pauses incremental application
    /// when it cannot hold the next change. It continues serving local reads at its applied
    /// position. While its connection remains usable, it retries the blocked change in order
    /// when capacity becomes available.
    /// </para>
    /// <para>
    /// A child that has to load the database again lets its old data go first, so it needs no room for
    /// both. When the budget holds the new data at neither of its two attempts, the child is
    /// <see cref="LatticeDatabaseStateEnum.Faulted"/> with the reason
    /// <see cref="LatticeStatusReasonEnum.Memory"/>.
    /// </para>
    /// </remarks>
    public long? MemoryLimit { get; init; }

    // One segment of the arena of the engine, the unit in which it takes native memory, and so the
    // smallest MemoryLimit: an arena holds at least one segment. Validate refuses an explicit value
    // below it, and the computed default is never less than it. The engine takes the default size
    // of its segments from here (Storage.ArenaOptions.SegmentSize), so that Validate and the arena
    // agree on it.
    internal const int ArenaSegmentSize = 4 * 1024 * 1024;

    // The scheme of the addresses of the replication transport, lattice://host:port, which Validate
    // checks a ListenUri and a MasterUri against.
    internal const string AddressScheme = "lattice";

    // The rule of DatabaseName as the refusals of Validate state it.
    private const string DatabaseNameRule = "one to 63 characters, each a lowercase ASCII letter, a digit, '-' or '_', the first a letter";

    /// <summary>
    /// Checks that the options describe a supported instance.
    /// When an address has an invalid form, the error names the option and the required form
    /// without including the supplied address.
    /// </summary>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.InvalidConfiguration"/>: a required value is missing, the
    /// <see cref="DatabaseName"/> breaks the rule it states, a
    /// timeout or a limit is out of its range, such as a limit that is set and not positive or a
    /// <see cref="MemoryLimit"/> that is set and smaller than 4 MiB, an address does not have the
    /// form that <see cref="ListenUri"/> states, or the values are incompatible.
    /// </exception>
    public void Validate()
    {
        if (string.IsNullOrEmpty(DatabaseName))
        {
            throw Invalid($"{nameof(DatabaseName)} is required for every role: {DatabaseNameRule}.");
        }

        if (!IsDatabaseName(DatabaseName))
        {
            throw Invalid($"{nameof(DatabaseName)} must have {DatabaseNameRule}.");
        }

        if (!IsFiniteTimeout(OperationRetention))
        {
            throw Invalid($"{nameof(OperationRetention)} must be positive and at most one day.");
        }

        if (!IsFiniteTimeout(OperationAdmissionTimeout))
        {
            throw Invalid($"{nameof(OperationAdmissionTimeout)} must be positive and at most one day.");
        }

        if (!IsFiniteTimeout(SynchronizationTimeout))
        {
            throw Invalid($"{nameof(SynchronizationTimeout)} must be finite and positive.");
        }

        if (!IsFiniteTimeout(LockAcquisitionTimeout))
        {
            throw Invalid($"{nameof(LockAcquisitionTimeout)} must be positive and at most one day.");
        }

        // Checked for every role: a child waits for its master by it, and a master bounds by it its own
        // open, the lookup of its host name and the wait of a connected child for its turn to load.
        if (!IsFiniteTimeout(OpenTimeout))
        {
            throw Invalid($"{nameof(OpenTimeout)} must be finite and positive.");
        }

        if (!IsFiniteTimeout(PersistenceAttemptTimeout))
        {
            throw Invalid($"{nameof(PersistenceAttemptTimeout)} must be positive and at most one day.");
        }

        if (!IsFiniteTimeout(PersistenceRecoveryTimeout))
        {
            throw Invalid($"{nameof(PersistenceRecoveryTimeout)} must be positive and at most one day.");
        }

        if (!IsFiniteTimeout(LeadershipCheckInterval))
        {
            throw Invalid($"{nameof(LeadershipCheckInterval)} must be positive and at most one day.");
        }

        if (CheckpointJournalBytes <= 0)
        {
            throw Invalid($"{nameof(CheckpointJournalBytes)} must be positive.");
        }

        if (!IsFiniteTimeout(CheckpointAge))
        {
            throw Invalid($"{nameof(CheckpointAge)} must be positive and at most one day.");
        }

        if (PendingDeliveryByteLimit is <= 0)
        {
            throw Invalid($"{nameof(PendingDeliveryByteLimit)} must be positive when set. Leave it null for the default.");
        }

        if (!IsFiniteTimeout(SlowPeerTimeout))
        {
            throw Invalid($"{nameof(SlowPeerTimeout)} must be positive and at most one day.");
        }

        if (ConcurrentChildLoadLimit <= 0)
        {
            throw Invalid($"{nameof(ConcurrentChildLoadLimit)} must be positive.");
        }

        if (!IsReconnectPause(ShortestReconnectPause))
        {
            throw Invalid($"{nameof(ShortestReconnectPause)} must be at least one millisecond and at most one day.");
        }

        if (!IsReconnectPause(LongestReconnectPause))
        {
            throw Invalid($"{nameof(LongestReconnectPause)} must be at least one millisecond and at most one day.");
        }

        if (ShortestReconnectPause > LongestReconnectPause)
        {
            throw Invalid($"{nameof(ShortestReconnectPause)} must not be above {nameof(LongestReconnectPause)}.");
        }

        // Zero is a value of its own: a read then does not wait at all.
        if (ReloadReadTimeout != TimeSpan.Zero && !IsFiniteTimeout(ReloadReadTimeout))
        {
            throw Invalid($"{nameof(ReloadReadTimeout)} must be zero, for no wait, or positive and at most one day.");
        }

        if (PeerSilenceTimeout is { } silence && (silence < TimeSpan.FromMilliseconds(3) || !IsFiniteTimeout(silence)))
        {
            throw Invalid($"{nameof(PeerSilenceTimeout)} must be at least three milliseconds and at most one day when it is set; leave it null for the default of the role.");
        }

        if (MemoryLimit is { } memory && memory < ArenaSegmentSize)
        {
            throw Invalid($"{nameof(MemoryLimit)} must be at least {ArenaSegmentSize} bytes, one segment of the memory of the engine, when it is set; leave it null for the default.");
        }

        if (ReadMemoryLimit is { } readMemory && readMemory <= 0)
        {
            throw Invalid($"{nameof(ReadMemoryLimit)} must be positive when it is set; leave it null for no limit.");
        }

        if (ReadTimeLimit is { } readTime && readTime <= TimeSpan.Zero)
        {
            throw Invalid($"{nameof(ReadTimeLimit)} must be positive when it is set; leave it null for no limit.");
        }

        switch (Role)
        {
            case LatticeRoleEnum.Master:
                ValidateMaster();
                break;
            case LatticeRoleEnum.Child:
                ValidateChild();
                break;
            default:
                throw Invalid($"Unknown role '{Role}'.");
        }
    }

    // The form of an address of the transport (see ListenUri): the scheme lattice, a host and a TCP port,
    // and nothing else; port 0 only where the system may choose the port, in a ListenUri. A relative
    // address has none of them.
    private static void CheckAddress(Uri address, string option, bool portMayBeChosen)
    {
        var firstPort = portMayBeChosen ? 0 : 1;
        if (!address.IsAbsoluteUri || !string.Equals(address.Scheme, AddressScheme, StringComparison.Ordinal)
            || address.AbsolutePath is not ("" or "/") || address.Query.Length > 0
            || address.Fragment.Length > 0 || address.UserInfo.Length > 0
            || address.Host.Length == 0 || address.Port < firstPort)
        {
            throw Invalid($"{option} must have the form {AddressScheme}://host:port with a port from {firstPort} to 65535.");
        }
    }

    // A wait must end: zero, negative, infinite and absurdly long values are refused.
    internal static bool IsFiniteTimeout(TimeSpan timeout) =>
        timeout > TimeSpan.Zero && timeout <= TimeSpan.FromDays(1);

    // A timer of the system rests for whole milliseconds, so one is the shortest pause.
    private static bool IsReconnectPause(TimeSpan pause) =>
        pause >= TimeSpan.FromMilliseconds(1) && IsFiniteTimeout(pause);

    // The rule of a DatabaseName: a rule of the contract, the same in every process, so that a name means
    // the same on every node. Every check of a name is made by it.
    internal static bool IsDatabaseName(string name)
    {
        if (name.Length is < 1 or > 63 || !char.IsAsciiLetterLower(name[0]))
        {
            return false;
        }

        foreach (var character in name)
        {
            if (!char.IsAsciiLetterLower(character) && !char.IsAsciiDigit(character) && character is not ('-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    private void ValidateMaster()
    {
        if (MasterUri is not null)
        {
            throw Invalid($"{nameof(MasterUri)} is not allowed for a master.");
        }

        if (ListenUri is { } listenUri)
        {
            CheckAddress(listenUri, nameof(ListenUri), portMayBeChosen: true);
        }

        switch (PersistenceMode)
        {
            case LatticePersistenceModeEnum.Durable:
                if (PersistenceProvider is null)
                {
                    throw Invalid($"A Durable master requires {nameof(PersistenceProvider)}.");
                }

                break;
            case LatticePersistenceModeEnum.MemoryOnly:
                if (PersistenceProvider is not null)
                {
                    throw Invalid($"{nameof(PersistenceProvider)} is not allowed in MemoryOnly mode.");
                }

                if (Schema is null)
                {
                    throw Invalid($"A MemoryOnly master requires {nameof(Schema)}.");
                }

                break;
            default:
                throw Invalid($"Unknown persistence mode '{PersistenceMode}'.");
        }
    }

    private void ValidateChild()
    {
        if (PersistenceMode != LatticePersistenceModeEnum.MemoryOnly)
        {
            throw Invalid("A child must explicitly select MemoryOnly persistence.");
        }

        if (MasterUri is null)
        {
            throw Invalid($"A child requires {nameof(MasterUri)}.");
        }

        CheckAddress(MasterUri, nameof(MasterUri), portMayBeChosen: false);

        if (ListenUri is not null)
        {
            throw Invalid($"{nameof(ListenUri)} is not allowed for a child.");
        }

        if (PersistenceProvider is not null)
        {
            throw Invalid($"{nameof(PersistenceProvider)} is not allowed for a child.");
        }

        if (Schema is not null)
        {
            throw Invalid($"{nameof(Schema)} is not allowed for a child; the schema comes from the master.");
        }
    }

    private static LatticeException Invalid(string message) =>
        new(LatticeErrorEnum.InvalidConfiguration, message);
}
