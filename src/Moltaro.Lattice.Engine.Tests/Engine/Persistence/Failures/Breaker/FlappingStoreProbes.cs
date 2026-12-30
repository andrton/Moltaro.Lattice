using System.Collections.Concurrent;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.Breaker;

// A store that fails at any point, by a seed: a commit it rolls back, one that never arrives, one whose reply is lost, a
// lookup, a confirmation of the leadership and a save of the base that fail. Writes, repeats, status requests,
// checkpoints and checks of the leadership share its turn, and the close comes in the middle of them
// (docs/design/milestone-1-engine-contract.md, "How a failure of the store ends"). A write that reports success is in
// the journal once, one that reports Unavailable is not, and only the close may leave one unknown.
public sealed class FlappingStoreProbes
{
    private const int Writers = 6;
    private const int WritesBeforeTheClose = 40;

    // The interval of the check of the leadership, and the longest pause between two confirmations.
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task What_a_write_reports_agrees_with_the_journal_however_the_store_fails(int seed)
    {
        var provider = new ControlledProvider();
        var leadership = new ControlledTime();
        var master = await OpenAsync(provider, attempt: Bound, leadership: leadership, recovery: TimeSpan.FromHours(1),
            interval: Interval);
        Fail(provider, new Random(seed));

        var reports = new ConcurrentQueue<Report>();
        using var stop = new CancellationTokenSource();

        // The clock of the leadership moves an interval each time the master arms a timer on it, from the first one on.
        // The hour of the recovery wait then passes only after thousands of failed confirmations, never while a thread
        // of the master pauses.
        var clock = DriveAsync(leadership, arms: 0, Task.Delay(Timeout.Infinite, stop.Token), Interval);
        var checkpoints = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested && master.State == LatticeDatabaseStateEnum.Ready)
            {
                try
                {
                    await master.CheckpointAsync(stop.Token);
                }
                catch (Exception failure) when (failure is IOException or ObjectDisposedException or OperationCanceledException)
                {
                    // The save or the move failed, as the store does here, or the master closed.
                }
                catch (LatticeException failure) when (master.State == LatticeDatabaseStateEnum.Closed &&
                    failure.Message == InstanceLifecycle.FaultedRefusal().Message)
                {
                    // The close ended a recovery with a group that may stand in the store. That faults the master, which
                    // refuses a checkpoint begun before the close. A master that faults while it is open fails the test.
                }

                await Task.Yield();
            }
        });

        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var written = 0;
        var writers = Enumerable.Range(0, Writers).Select(writer => Task.Run(() =>
            WriteAsync(master, writer, new Random((seed * 100) + writer), reports, () =>
            {
                if (Interlocked.Increment(ref written) == Writers * WritesBeforeTheClose)
                {
                    closing.TrySetResult();
                }
            }))).ToArray();
        await Task.WhenAny(closing.Task, Task.WhenAll(writers)).WaitAsync(Bound);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);

        await master.CloseAsync().AsTask().WaitAsync(Bound);
        await Task.WhenAll(writers).WaitAsync(Bound);
        await stop.CancelAsync();
        await Task.WhenAll(clock, checkpoints).WaitAsync(Bound);

        var journal = provider.Journal.GroupBy(entry => entry.OperationId).ToDictionary(group => group.Key, group => group.Count());
        Assert.All(journal.Values, count => Assert.Equal(1, count));
        foreach (var report in reports)
        {
            if (report.Failure is null)
            {
                Assert.True(journal.ContainsKey(report.Id), "A write that reported success is not in the journal.");
            }
            else if (report.Failure == LatticeErrorEnum.Unavailable)
            {
                Assert.False(journal.ContainsKey(report.Id), "A write that reported Unavailable is in the journal.");
            }
            else
            {
                Assert.True(report.Failure == LatticeErrorEnum.IndeterminateOutcome && report.AtClose, $"A write reported {report.Failure} before the close.");
            }
        }

        Assert.Contains(reports, report => report.Failure is null);

        // What a reopen reads is what the last write of each writer that is in the journal left.
        Clear(provider);
        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        foreach (var last in reports.Where(report => journal.ContainsKey(report.Id)).GroupBy(report => report.Key).Select(group => group.Last()))
        {
            Assert.Equal(last.Length, reopened.Set("Piece").Get(last.Key)?.Get<string>("Name")?.Length);
        }
    }

    // One writer owns one key. A write reported Unavailable is sometimes repeated under its operation ID, which a retry may do.
    private static async Task WriteAsync(EngineDatabase master, int writer, Random random, ConcurrentQueue<Report> reports, Action written)
    {
        var pieces = master.Set<PieceSchema.Piece>();
        for (var length = 1; ; length++)
        {
            try
            {
                var result = await pieces.UpsertAsync(PieceSchema.Of(writer, length));
                reports.Enqueue(new Report(result.OperationId, writer, length, null, false));
                if (random.Next(4) == 0)
                {
                    var again = await pieces.UpsertAsync(PieceSchema.Of(writer, length), result.OperationId);
                    Assert.Equal(result.Position, again.Position);
                }

                if (random.Next(4) == 0)
                {
                    var status = await master.GetOperationStatusAsync(result.OperationId);
                    Assert.True(status.State is LatticeOperationStateEnum.Committed or LatticeOperationStateEnum.Unknown, $"A committed write has the status {status.State}.");
                }
            }
            catch (LatticeException failure) when (failure.OperationId is { IsValid: true } id)
            {
                // The report of a repeat, whose first write succeeded, says nothing of the journal.
                if (reports.All(report => report.Id != id))
                {
                    reports.Enqueue(new Report(id, writer, length, failure.Error, master.State != LatticeDatabaseStateEnum.Ready));
                }
            }
            catch (Exception failure) when (failure is ObjectDisposedException or LatticeException)
            {
                if (master.State != LatticeDatabaseStateEnum.Ready)
                {
                    return;
                }
            }

            written();
            if (master.State != LatticeDatabaseStateEnum.Ready)
            {
                return;
            }
        }
    }

    private static void Fail(ControlledProvider provider, Random random)
    {
        var gate = new Lock();
        int Next(int most)
        {
            lock (gate)
            {
                return random.Next(most);
            }
        }

        provider.Committing = async _ =>
        {
            await Task.Yield();
            switch (Next(12))
            {
                case 0: throw new LatticeException(LatticeErrorEnum.Unavailable, "Rolled back.");
                case 1: throw new IOException("The commit never arrived.");
                case 2: throw new LatticeException(LatticeErrorEnum.LeadershipLost, "The connection had ended.");
            }
        };
        provider.Committed = () =>
        {
            if (Next(10) == 0)
            {
                throw new IOException("The reply to the commit was lost.");
            }
        };
        provider.LookingUp = async _ =>
        {
            await Task.Yield();
            switch (Next(8))
            {
                case 0: throw new LatticeException(LatticeErrorEnum.Unavailable, "The lookup was refused.");
                case 1: throw new IOException("The lookup lost its connection.");
            }
        };
        provider.Confirming = async _ =>
        {
            await Task.Yield();
            return Next(4) != 0 ? true : throw new IOException("The store did not answer.");
        };
        provider.Saving = (_, _) => Next(4) == 0 ? throw new IOException("The save failed.") : Task.CompletedTask;
        provider.Moving = _ => Next(4) == 0 ? throw new IOException("The move failed.") : Task.CompletedTask;
    }

    private static void Clear(ControlledProvider provider)
    {
        provider.Committing = null;
        provider.Committed = null;
        provider.LookingUp = null;
        provider.Confirming = null;
        provider.Saving = null;
        provider.Moving = null;
    }

    private sealed record Report(LatticeOperationId Id, long Key, int Length, LatticeErrorEnum? Failure, bool AtClose);
}
