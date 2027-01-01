using System.Net.Sockets;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites.LoadingPeer;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.ChildSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites.Breaker;

// One child after another behind one link, and the masters that lead one database after another. The child needs a load again
// and again and is held in it at the place of the turn, while its application writes, waits, reads and locks; some of the
// writes are under way when the child loses its master. The clocks of delivery and of silence move only when the world moves
// them, so that nothing but the event of the turn ends a connection.
internal sealed class LoadsInTurn(Random random) : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = new LatticeDatabaseOptions().SlowPeerTimeout;

    // Above what the writes of a turn take, and below OutgrowingWrites of OutgrowingData.
    private const long Limit = 64 * 1024;

    private const int OutgrowingWrites = 3;

    private const int OutgrowingData = 40 * 1024;

    private const int BasePieces = 24;

    private readonly List<string> _happened = [];

    // What the callers of the writes of the children know: whether each ran.
    private readonly Dictionary<long, bool> _told = [];

    private ControlledProvider _store = new();

    private ControlledTime _delivery = new();

    // The last move of that clock by a close of the master, which can wait for the release of its store.
    private Task _passing = Task.CompletedTask;

    private ControlledTime _silence = new();

    private EngineDatabase _master = null!;

    private ReturningLink _link = null!;

    private EngineDatabase? _child;

    private CountingNativeAllocator _memory = new();

    private CountedTime _childTime = new();

    private SignsOfLife _signs = new();

    private CancellationTokenSource _opening = new();

    private Task _open = Task.CompletedTask;

    // The hold of the turn: where, after how many passes of that place, and what the child does when it goes on.
    private Hold? _hold;

    private volatile bool _sendFails;

    // The sends of the turn take so long, whatever ends meanwhile.
    private TimeSpan _sendTakes;

    private int _sending;

    private volatile bool _hadTwoSenders;

    private long _key = 1_000;

    // The loads begun, and the first of them that the hold of the turn is for.
    private int _loads;

    private int _heldFrom;

    private int _known;

    private int _refused;

    public string Describe() =>
        $"{_loads} loads, {_known} writes that ran and {_refused} that did not; {string.Join(", ", _happened)}";

    public async Task StartAsync()
    {
        await OpenMasterAsync();
        for (var key = 1; key <= BasePieces; key++)
        {
            await Returning.InsertAsync(_master, key);
        }

        _link = ReturningLink.Start(_master.ListenUri!);
    }

    // A load is held, once or twice, and in the end the child follows or is gone, with nothing left of any load.
    public async Task TurnAsync()
    {
        var again = _child is not null;
        var calls = new List<Task>();
        var kept = again ? await _child!.Locks.AcquireExclusiveAsync("kept").AsTask().WaitAsync(Bound) : null;
        for (var held = 0; held < 3; held++)
        {
            var place = Place(again);
            var happens = Event(place, again);
            _sendTakes = TimeSpan.FromMilliseconds(random.Next(3) == 0 ? random.Next(1, 40) : 0);
            _happened.Add($"{(again ? "" : "first ")}{(held > 0 ? "then " : "")}{place} {happens}");
            using var hold = new Hold(place, place == LoadPlaceEnum.Change ? random.Next(3) : 0);
            Volatile.Write(ref _heldFrom, Volatile.Read(ref _loads) + (held == 0 ? 1 : 0));
            Volatile.Write(ref _hold, hold);
            if (held == 0)
            {
                calls.AddRange(await BeginLoadAsync());
            }

            if (!await ReachedAsync(hold))
            {
                // The load before this one was good after all.
                _happened.Add("not reached");
                break;
            }

            var attempts = _link.Attempts;
            if (again && held == 0)
            {
                if (hold.Place is LoadPlaceEnum.Following or LoadPlaceEnum.Confirming)
                {
                    await Eventually.HoldsAsync(() => _child!.State == LatticeDatabaseStateEnum.Ready, () => $"The child is not Ready: {Returning.Describe(_child!)}.");
                }

                calls.AddRange(Begin(_child!));
            }

            var ending = HappenAsync(happens, hold, held);
            if (happens == LoadEventEnum.None)
            {
                // The time counts for a child that has confirmed its load.
                await BoundedWait.ForAsync(ending, "The time that passes during the load");
            }
            else if (random.Next(2) == 0)
            {
                await Task.WhenAny(ending, Task.Delay(random.Next(1, 20)));
            }

            hold.Release();
            await BoundedWait.ForAsync(ending, "The event of the load");
            if (happens == LoadEventEnum.None && held == 0)
            {
                await SettleAsync();
                Assert.True(attempts == _link.Attempts, $"The child connected {_link.Attempts - attempts} times more, and nothing but time had passed.");
                break;
            }

            if (_child is null || !again || random.Next(3) != 0)
            {
                break;
            }
        }

        Volatile.Write(ref _hold, null);
        await SettleAsync();
        await BoundedWait.ForAsync(Task.WhenAll(calls), "The calls on the child");
        if (kept is not null)
        {
            Assert.True(kept.LockLostToken.IsCancellationRequested, "A child that lost its master holds a lock of before.");
            await kept.DisposeAsync();
        }

        await ExpectAsync();
    }

    public async Task EndAsync()
    {
        if (_child is not null)
        {
            await CloseChildAsync();
        }

        await ExpectNothingKeptAsync(children: 0);
    }

    public async ValueTask DisposeAsync()
    {
        Volatile.Read(ref _hold)?.Release();
        if (_child is not null)
        {
            // Only a turn that failed leaves its child, and a close that hangs as well must not hide what failed.
            await BoundedWait.ForAsync(_child.DisposeAsync().AsTask(), "The close of the child").ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await BoundedWait.ForAsync(_open, "The open of the child").ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        if (_link is not null)
        {
            await _link.DisposeAsync();
        }

        if (_master is not null)
        {
            await CloseMasterAsync();
        }

        _opening.Dispose();
    }

    private LoadPlaceEnum Place(bool again)
    {
        while (true)
        {
            var place = (LoadPlaceEnum)random.Next((int)LoadPlaceEnum.Confirmed + 1);
            if (again || place is not (LoadPlaceEnum.Built or LoadPlaceEnum.Published))
            {
                return place;
            }
        }
    }

    private LoadEventEnum Event(LoadPlaceEnum place, bool again)
    {
        while (true)
        {
            var happens = (LoadEventEnum)random.Next((int)LoadEventEnum.LeadershipLost + 1);
            var fits = happens switch
            {
                // The master waits for no byte of the child before the end of the base, or while it takes one in.
                LoadEventEnum.Silent => place is not (LoadPlaceEnum.Base or LoadPlaceEnum.Confirmed),
                LoadEventEnum.Defect => place is LoadPlaceEnum.Change or LoadPlaceEnum.Built,
                LoadEventEnum.OpenCancelled => !again,
                _ => true,
            };
            if (fits)
            {
                return happens;
            }
        }
    }

    private async Task HappenAsync(LoadEventEnum happens, Hold hold, int held)
    {
        switch (happens)
        {
            case LoadEventEnum.None:
                for (var writes = random.Next(4); writes > 0; writes--)
                {
                    await WriteAsync(_master);
                }

                if (hold.Place != LoadPlaceEnum.Base)
                {
                    // The child can have the whole load before the master has ended the last send of it, whose deadline counts
                    // until then: the master waits for the child after that. At a later hold the event before can have ended the
                    // connection. The wait is shorter than the hold, which lets go by itself and would hide a master that never waits.
                    if (held == 0 && hold.Place != LoadPlaceEnum.Confirmed)
                    {
                        await Eventually.HoldsAsync(() => _silence.TimersDueIn(SilenceTimeout) == 1,
                            () => $"The child has its load, and the master does not wait for it: {MasterHolds()}.", Bound / 2);
                    }

                    Pass(_delivery, TimeSpan.FromHours(1));
                }

                break;
            case LoadEventEnum.Lost:
                _link.Passes[^1].Cut();
                break;
            case LoadEventEnum.LostByTheChild:
                _link.Passes[^1].LoseChildSide();
                break;
            case LoadEventEnum.SendFailed:
                _sendFails = true;
                break;
            case LoadEventEnum.Silent:
                await MasterWaitsAsync(_silence);
                Pass(_silence, SilenceTimeout);
                break;
            case LoadEventEnum.Outgrown:
                for (var writes = OutgrowingWrites; writes > 0; writes--)
                {
                    await WriteAsync(_master, OutgrowingData);
                }

                break;
            case LoadEventEnum.Defect:
                hold.Fails = true;
                break;
            case LoadEventEnum.ChildClosed:
                await CloseChildAsync();
                break;
            case LoadEventEnum.OpenCancelled:
                await _opening.CancelAsync();
                break;
            case LoadEventEnum.MasterClosed:
                await LeadAnewAsync(_store);
                break;
            case LoadEventEnum.LeadershipLost:
                _store.Confirming = _ => Task.FromResult(false);
                _store.Committing = _ => throw new LatticeException(LatticeErrorEnum.LeadershipLost, "Another session leads.");
                await Assert.ThrowsAsync<LatticeException>(() => WriteAsync(_master).WaitAsync(Bound));
                await LeadAnewAsync(_store.Copy());
                break;
        }
    }

    // The next master of the database, to which the link leads from now on.
    private async Task LeadAnewAsync(ControlledProvider store)
    {
        _link.Refusing = true;
        await CloseMasterAsync();
        _store = store;
        await OpenMasterAsync();
        _link.LeadTo(_master.ListenUri!);
        _link.Refusing = false;
    }

    private async Task OpenMasterAsync()
    {
        (_delivery, _passing, _silence) = (new ControlledTime(), Task.CompletedTask, new ControlledTime());
        _master = await DeliveryMaster.OpenAsync(Limit, silence: SilenceTimeout, store: _store, inputs: new EngineTestInputs
        {
            DeliveryTime = _delivery,
            ChildSilenceTime = _silence,
            DisableBackgroundMaintenance = true,
            BeforeMasterSend = (bytes, _) => BeforeMasterSendAsync(bytes),
            BeforeMasterAcknowledgement = _ => At(LoadPlaceEnum.Confirmed),
        });
    }

    // It waits for its children no longer than its clock says, which passes here. The release of its store counts its OpenTimeout
    // by the same clock, and nothing of that passes: a move waits until the release has ended. Its deadline alone is a source of
    // a token on this clock, since no load waits here for a turn or for memory.
    private async Task CloseMasterAsync()
    {
        var closing = _master.CloseAsync().AsTask();
        using var bound = new CancellationTokenSource(Bound);
        while (await Task.WhenAny(closing, Task.Delay(5)) != closing)
        {
            Assert.False(bound.IsCancellationRequested, "The master does not close.");
            if (_passing.IsCompleted)
            {
                _delivery.DeliverDueTimers();
                _passing = _delivery.AdvanceOnceEndedAsync(Timeout, state => state is CancellationTokenSource);
            }
        }

        await closing;
    }

    // Changes made during the base, so that the child has some to apply before it is Ready.
    private async ValueTask BeforeMasterSendAsync(ReadOnlyMemory<byte> bytes)
    {
        if (WireFrame.TryTake(bytes.Span, out var first) && first.Kind == FrameKindEnum.HelloReply
            && WireFrame.TryTake(bytes.Span[first.Bytes.Length..], out var second) && second.Kind == FrameKindEnum.Schema)
        {
            Interlocked.Increment(ref _loads);
            try
            {
                await WriteAsync(_master);
                await WriteAsync(_master);
                await WriteAsync(_master);
            }
            catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.LeadershipLost)
            {
                // This master does not write any more.
            }
        }

        if (first?.Kind == FrameKindEnum.Transaction && HoldOf(LoadPlaceEnum.Sending) is { } ofAChange)
        {
            await ofAChange.AtAsync();
        }
        else if (_master.Counters.ActiveCaptures == 1 && HoldOf(LoadPlaceEnum.Base) is { } ofTheBase)
        {
            await ofTheBase.AtAsync();
        }
    }

    // Null at another place, and in what came before the load that is to be held.
    private Hold? HoldOf(LoadPlaceEnum place) =>
        Volatile.Read(ref _hold) is { } hold && hold.Place == place && Volatile.Read(ref _loads) >= Volatile.Read(ref _heldFrom) ? hold : null;

    private Task<LatticeWriteResult> WriteAsync(EngineDatabase node, int? data = null) =>
        node.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Interlocked.Increment(ref _key), 8, data: data)).AsTask();

    // The child opens, or loses more than the master keeps for it. Returns the writes that were under way.
    private async Task<List<Task>> BeginLoadAsync()
    {
        if (_child is not { } child)
        {
            OpenChild();
            return [];
        }

        var writes = Enumerable.Range(0, 4).Select(_ => Task.Run(() => WriteUntilKnownAsync(child, Interlocked.Increment(ref _key)))).ToList();
        if (random.Next(4) != 0)
        {
            await writes[random.Next(4)].WaitAsync(Bound);
        }

        _link.Refusing = true;
        _link.Passes[^1].Cut();
        await Eventually.HoldsAsync(() => Read(tail => tail.ClaimCount) == 1, "The master holds nothing for the child it lost.");
        await WriteAsync(_master);
        Pass(_delivery, Timeout);
        await Eventually.HoldsAsync(() => Read(tail => tail.CursorCount) == 0, "The master keeps the changes of a lost child beyond its time.");
        await WriteAsync(_master);
        _link.Refusing = false;
        return writes;
    }

    private void OpenChild()
    {
        (_memory, _childTime, _signs, _opening) = (new CountingNativeAllocator(), new CountedTime(), new SignsOfLife(), new CancellationTokenSource());

        var options = Returning.ChildOptions(_link.Address, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(10), reloadRead: TimeSpan.FromHours(1));
        var child = EngineDatabase.Create(options, new EngineTestInputs
        {
            Allocator = _memory,

            // It comes back by itself, on the time of the machine. The silence of its idle master stands still: a child that
            // came back for that would confirm by it alone.
            DeliveryTime = _childTime,
            ChildSilenceTime = _signs.Time,
            BeforeChildPreparationMember = _ => At(LoadPlaceEnum.Change),
            AtReloadStep = step =>
            {
                switch (step)
                {
                    case ReloadStepEnum.CaughtUp:
                        At(LoadPlaceEnum.Built);
                        break;
                    case ReloadStepEnum.Published:
                        At(LoadPlaceEnum.Published);
                        break;
                }
            },
            BeforeChildFollowing = () => At(LoadPlaceEnum.Following),
            BeforeChildSendAdmission = BeforeChildSend,
            ChildSocketSend = SendAsync,
        });
        _child = child;
        _open = Task.Run(() => child.OpenAsync(_opening.Token).AsTask(), CancellationToken.None);
    }

    private void BeforeChildSend(ReadOnlyMemory<byte> bytes)
    {
        if (!WireFrame.TryTake(bytes.Span, out var frame))
        {
            return;
        }

        switch (frame.Kind)
        {
            case FrameKindEnum.Heartbeat:
                At(LoadPlaceEnum.SignOfLife);
                break;
            case FrameKindEnum.Applied:
                At(LoadPlaceEnum.Confirming);
                break;
        }
    }

    private async ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        _hadTwoSenders |= Interlocked.Increment(ref _sending) > 1;
        try
        {
            if (_sendTakes > TimeSpan.Zero)
            {
                await Task.Delay(_sendTakes, CancellationToken.None);
            }

            if (_sendFails)
            {
                _sendFails = false;
                throw new SocketException((int)SocketError.ConnectionReset);
            }

            return await socket.SendAsync(bytes, SocketFlags.None, token);
        }
        finally
        {
            Interlocked.Decrement(ref _sending);
        }
    }

    private void At(LoadPlaceEnum place) => HoldOf(place)?.At();

    // Whether the load came to the place. Another one that began before the hold can be good without it.
    private async Task<bool> ReachedAsync(Hold hold)
    {
        await Eventually.HoldsAsync(() => hold.IsReached || Follows() || (_open.IsCompleted && !_open.IsCompletedSuccessfully),
            () => $"The load did not come to {hold.Place}: {Returning.Describe(_child!)}.");

        // The child is Ready a moment before it says so and its master knows.
        for (var looks = 0; looks < 20 && !hold.IsReached && hold.Place >= LoadPlaceEnum.Confirming; looks++)
        {
            await Task.Delay(5);
        }

        return hold.IsReached;
    }

    private bool Follows() => _open.IsCompletedSuccessfully && Returning.FollowsAt(_child!, _master.Position);

    // The calls of an application on a child that loads again.
    private IEnumerable<Task> Begin(EngineDatabase child)
    {
        var last = _master.Position;
        yield return Task.Run(() => WriteUntilKnownAsync(child, Interlocked.Increment(ref _key)));
        yield return Task.Run(() => WriteUntilKnownAsync(child, Interlocked.Increment(ref _key)));
        yield return Task.Run(async () =>
        {
            if (await OrClosedAsync(child, async () => await child.WaitForPositionAsync(last, ReplicationNodes.BeyondTheBound)))
            {
                // It can load again since, and has no position meanwhile.
                Assert.True(child.GetLocalStatus().Position is not { } position || position.Sequence >= last.Sequence, $"The wait for {last} ended on a child at {child.GetLocalStatus().Position}.");
            }
        });
        yield return Task.Run(() => OrClosedAsync(child, async () =>
        {
            var piece = await OwnThread.Run(() => child.Set<PieceSchema.Piece>().Get(1L));
            Assert.NotNull(piece);
        }));
        yield return Task.Run(() => OrClosedAsync(child, async () =>
        {
            await using var handle = await child.Locks.AcquireExclusiveAsync("turn");
        }, needsTheMaster: true));
    }

    // False when the child refused the call because it is closed, or has no master for a call that needs one.
    private static async Task<bool> OrClosedAsync(EngineDatabase child, Func<Task> call, bool needsTheMaster = false)
    {
        try
        {
            await call().WaitAsync(2 * Bound);
            return true;
        }
        catch (Exception exception) when (child.State == LatticeDatabaseStateEnum.Closed && exception is ObjectDisposedException or LatticeException { Error: LatticeErrorEnum.Unavailable })
        {
            return false;
        }
        catch (LatticeException exception) when (needsTheMaster && exception.Error is LatticeErrorEnum.Unavailable or LatticeErrorEnum.IndeterminateOutcome)
        {
            return false;
        }
    }

    // A write whose outcome is unknown is repeated under its ID, and at the master once the child is closed.
    private async Task WriteUntilKnownAsync(EngineDatabase child, long key)
    {
        LatticeOperationId? id = null;
        while (true)
        {
            try
            {
                var set = child.Set<PieceSchema.Piece>();
                var piece = PieceSchema.Of(key, 8);
                var result = await (id is { } repeat ? set.InsertAsync(piece, repeat) : set.InsertAsync(piece)).AsTask().WaitAsync(2 * Bound);
                Assert.True(id is null || id == result.OperationId, $"A repeat of {id} was answered for {result.OperationId}.");
                Tell(key, ran: true);
                return;
            }
            catch (LatticeException exception) when (exception.CommittedPosition is not null)
            {
                Tell(key, ran: true);
                return;
            }
            catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.IndeterminateOutcome)
            {
                id ??= exception.OperationId;
            }
            catch (Exception exception) when (exception is ObjectDisposedException or LatticeException { Error: LatticeErrorEnum.Unavailable })
            {
                if (id is not { } unknown)
                {
                    Tell(key, ran: false);
                    return;
                }

                if (child.State == LatticeDatabaseStateEnum.Closed)
                {
                    // The master can still run what it had from the last connection: the repeat joins that and has its answer.
                    EndPasses(but: 0);
                    await MasterServesAsync(_master, children: 0);
                    var answer = await _master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(key, 8), unknown).AsTask().WaitAsync(Bound);
                    Assert.True(answer.OperationId == unknown, $"A repeat of {unknown} at the master was answered for {answer.OperationId}.");
                    Tell(key, ran: true);
                    return;
                }
            }

            await Task.Delay(1);
        }
    }

    private void Tell(long key, bool ran)
    {
        lock (_told)
        {
            _told.Add(key, ran);
        }

        _ = ran ? Interlocked.Increment(ref _known) : Interlocked.Increment(ref _refused);
    }

    // The child follows its master, or its first load failed and it is gone.
    private async Task SettleAsync()
    {
        if (_child is not { } child)
        {
            return;
        }

        try
        {
            await BoundedWait.ForAsync(_open, "The open of the child", Bound, () => $"its master has {MasterHolds()}");
        }
        catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException or LatticeException { Error: LatticeErrorEnum.Unavailable })
        {
            _happened.Add($"no open ({exception.GetType().Name})");
            _child = null;
            await ExpectNothingLeftAsync(child);
            await BoundedWait.ForAsync(child.DisposeAsync().AsTask(), "The close of a child whose open failed");
            return;
        }

        await Eventually.HoldsAsync(Follows, () => $"The child does not follow its master at {_master.Position}: {Returning.Describe(child)} at {child.GetLocalStatus().Position}.");
    }

    private async Task CloseChildAsync()
    {
        var child = _child!;
        await BoundedWait.ForAsync(child.CloseAsync().AsTask(), "The close of the child");
        _child = null;
        await Task.WhenAny(_open, Task.Delay(Bound));
        Assert.True(_open.IsCompleted, "The open of a closed child goes on.");
        await ExpectNothingLeftAsync(child);
    }

    private async Task ExpectNothingLeftAsync(EngineDatabase child)
    {
        await Eventually.HoldsAsync(() => (_signs.Time.LiveTimers, _childTime.LiveTimers) == (0, 0),
            () => $"A child that is gone left {_signs.Time.LiveTimers} timers of its signs of life and {_childTime.LiveTimers} others.");
        _memory.ExpectEverythingReturned();
        Assert.Equal(0, child.Budget.Charged);
    }

    // Both sides hold the same, every caller was told the truth, and the master keeps nothing but the place of the child.
    private async Task ExpectAsync()
    {
        Assert.False(_hadTwoSenders, "Two senders of one child sent at once.");
        foreach (var pass in _link.Passes)
        {
            var said = pass.FromChild.Select(frame => frame.Kind).FirstOrDefault(kind => kind is not (FrameKindEnum.Hello or FrameKindEnum.Heartbeat), FrameKindEnum.Applied);
            Assert.True(said == FrameKindEnum.Applied, $"A child sent a {said} before it had said that it is Ready.");
        }

        var there = _master.Set<PieceSchema.Piece>().Enumerate().Select(piece => piece.Id).ToHashSet();
        foreach (var (key, ran) in _told)
        {
            Assert.True(ran == there.Contains(key), $"The caller of the write {key} was told that it {(ran ? "ran" : "did not run")}, and it is {(ran ? "not " : "")}there.");
        }

        // A child that closed before its next send left it for the next one.
        _sendFails = false;
        if (_child is null)
        {
            await ExpectNothingKeptAsync(children: 0);
            return;
        }

        await AnsweredAsync(_child);
        await Eventually.HoldsAsync(Follows, () => $"The child does not follow its master at {_master.Position} after the last write: {Returning.Describe(_child)}.");
        Pieces.ExpectSameAt(_master, _child);
        var attempts = _link.Attempts;

        // Follows asks the child alone. It can have the answer to the release of its lock, or have confirmed the last write,
        // before the master has ended that send or taken that in, and the time would count against it. The bytes of the tail
        // do not tell: the claim of a lost load keeps them for its time.
        await Eventually.HoldsAsync(HasConfirmed, () => $"The child follows its master, and the master waits for it: {MasterHolds()}.");
        var before = MasterHolds();
        await ExpectNothingKeptAsync(children: 1);
        Assert.True(Follows() && attempts == _link.Attempts,
            $"The child that had confirmed everything was given up: {Returning.Describe(_child)}, {_link.Attempts - attempts} connections more. Before the time passed: {before}.");
    }

    // The place first: once the child has confirmed the last write, no send begins, and one that has ended stays so.
    private bool HasConfirmed() =>
        ConnectionProbe.Places(_master).Where(place => !place.IsLost).ToList() is [{ Loads: false } connected]
        && connected.Acknowledged == _master.Position.Sequence && UnsentBytes().All(bytes => bytes == 0);

    private IEnumerable<int> UnsentBytes() => ConnectionProbe.Connections(_master).Select(connection => ConnectionProbe.Frames(connection).PendingBytes);

    private string MasterHolds()
    {
        var places = ConnectionProbe.Places(_master).Select(place => $"[acknowledged {place.Acknowledged} sent {place.Sent} loading {place.Loads} lost {place.IsLost}]");
        return $"unconfirmed {Read(tail => tail.PendingBytes)}, position {_master.Position}, sends [{string.Join(' ', UnsentBytes())}], places {string.Join(' ', places)}";
    }

    // A connection the child has not noticed to be lost refuses it once.
    private static async Task AnsweredAsync(EngineDatabase child)
    {
        using var bound = new CancellationTokenSource(Bound);
        while (true)
        {
            try
            {
                await Returning.AnsweredAsync(child);
                return;
            }
            catch (LatticeException exception) when (exception.Error is LatticeErrorEnum.Unavailable or LatticeErrorEnum.IndeterminateOutcome && !bound.IsCancellationRequested)
            {
                await Task.Delay(1);
            }
        }
    }

    // The sides that a child alone lost say nothing to the master until they end.
    private void EndPasses(int but)
    {
        foreach (var pass in _link.Passes.SkipLast(but))
        {
            pass.Cut();
        }
    }

    private async Task ExpectNothingKeptAsync(int children)
    {
        EndPasses(but: children);
        await MasterServesAsync(_master, children);
        Pass(_delivery, Timeout);
        await Eventually.HoldsAsync(() => Read(tail => (tail.CursorCount, tail.ClaimCount, tail.PendingBytes)) == (children, 0, 0L),
            () => $"The master keeps {Read(tail => (tail.CursorCount, tail.ClaimCount, tail.PendingBytes))} places, claims and bytes for {children} children.");
        Assert.Equal(0, _master.Counters.ActiveCaptures);
        Assert.True(children > 0 || Read(tail => tail.CapacityBytes + tail.MetadataCapacityBytes) == 0, "The master keeps memory for no child.");
        await using var turn = await _master.Locks.AcquireExclusiveAsync("turn").AsTask().WaitAsync(Bound);
        await using var kept = await _master.Locks.AcquireExclusiveAsync("kept").AsTask().WaitAsync(Bound);
    }

    private T Read<T>(Func<DeliveryTail, T> read)
    {
        var tail = _master.Parts!.Delivery;
        lock (tail.Writes)
        {
            return read(tail);
        }
    }

    // The next pass of the place after so many others is held, once.
    private sealed class Hold(LoadPlaceEnum place, int passes) : IDisposable
    {
        private readonly HeldEngineCallback _held = new();

        private int _left = passes;

        private volatile bool _isReached;

        public LoadPlaceEnum Place => place;

        public bool IsReached => _isReached;

        public bool Fails { get; set; }

        public void At()
        {
            if (Interlocked.Decrement(ref _left) != -1)
            {
                return;
            }

            _isReached = true;
            _held.Hold();
            if (Fails)
            {
                throw new InvalidOperationException("A defect of the child.");
            }
        }

        public async ValueTask AtAsync()
        {
            if (Interlocked.Decrement(ref _left) == -1)
            {
                _isReached = true;
                await _held.HoldAsync();
            }
        }

        public void Release() => _held.Release();

        public void Dispose() => _held.Dispose();
    }
}
