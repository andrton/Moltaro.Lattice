using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming.Probes;

// A storage recovery wait no longer than the longest pause between two questions, or shorter. A window in which the store
// is asked nothing has no answer and ends the master, although its server answers and only the standby is away.
public sealed class ShortRecoveryProbes
{
    private const int Windows = 5;
    private const int StepsPerWindow = 4;

    // The timers on the clock of the leadership while a window waits between two questions: its end, the pause, and the next
    // check of the leadership.
    private const int Waiting = 3;

    private readonly StoreWithStandby _store = new();
    private LatticeOperationId _id;
    private int _steps;

    [Theory]
    [InlineData(1_000, true)]
    [InlineData(500, false)]
    public async Task A_master_stays_Ready_over_many_short_windows_and_settles_its_told_write_once_the_store_confirms(int recovery, bool reaches)
    {
        var window = TimeSpan.FromMilliseconds(recovery);
        await using var master = await OpenAsync(_store.Provider, _store.Time, id => _id = id, attempt: TimeSpan.FromHours(1),
            leadership: _store.Leadership, recovery: window, interval: TimeSpan.FromDays(1));
        var pieces = master.Set<PieceSchema.Piece>();
        _store.LoseStandby(reaches);
        var told = pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        var id = _id;
        await DriveAsync(master, window, () => told.IsCompleted);
        await FailureAsync(told, LatticeErrorEnum.IndeterminateOutcome, id);

        var before = _steps;
        await DriveAsync(master, window, () => _steps == before + (Windows * StepsPerWindow));
        Assert.Equal((LatticeDatabaseStateEnum.Ready, LatticeStatusReasonEnum.StoreNotConfirming), (master.State, master.GetLocalStatus().Reason));
        Assert.Null(pieces.Get(1L));

        _store.ReturnStandby();
        await DriveAsync(master, window, () => master.GetLocalStatus() is { Reason: LatticeStatusReasonEnum.None, QueuedWrites: 0 });
        Assert.Equal(reaches ? 4 : null, pieces.Get(1L)?.Name.Length);
        Assert.Equal(1, _store.Sends(id));
        var next = await pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask().WaitAsync(TestWait.Bound);
        Assert.Equal(reaches ? 2UL : 1UL, next.Position.Sequence);
    }

    // Moves the clock a part of a window at a time until the condition holds. The end of a window and the first pause in it
    // are armed one after the other: a clock that moved between the two would let the pause end with the window.
    private async Task DriveAsync(EngineDatabase master, TimeSpan window, Func<bool> until)
    {
        var last = _steps + (2 * Windows * StepsPerWindow);
        while (true)
        {
            await Eventually.HoldsAsync(() => until() || master.State != LatticeDatabaseStateEnum.Ready || _store.Leadership.ArmedTimers == Waiting,
                () => $"The master waits for nothing on the clock of its windows. {Describe(master)}");
            Assert.True(master.State == LatticeDatabaseStateEnum.Ready, $"The server answers, and the master has ended. {Describe(master)}");
            if (until())
            {
                return;
            }

            Assert.True(_steps < last, $"What the test waits for did not come within {2 * Windows} windows. {Describe(master)}");
            _steps++;
            _store.Leadership.Advance(window / StepsPerWindow);
            _store.Leadership.DeliverDueTimers();
        }
    }

    private string Describe(EngineDatabase master)
    {
        var status = master.GetLocalStatus();
        return $"After {_steps} parts of a window it is {status.State} with the reason {status.Reason} and {status.QueuedWrites} writes, and the store " +
            $"answered {_store.Answers} times that it does not confirm.";
    }
}
