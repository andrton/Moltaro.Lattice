using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.Breaker;

// Probes against "a wait succeeds only on a child that holds the write it waits for": one child that goes at random from copy
// to copy of one database, each led by masters of its own, so that the copies share a history and part in their leaderships.
// The probe keeps the writes each copy holds, taken from the results of the writes and never from the leaderships.
public sealed class BetweenCopiesProbes(ITestOutputHelper output)
{
    // Raised by hand for a long run.
    private static readonly int Runs = Number("LATTICE_BREAKER_RUNS", 4);

    private static readonly int Moves = Number("LATTICE_BREAKER_MOVES", 12);

    private static readonly int FirstSeed = Number("LATTICE_BREAKER_SEED", 1);

    private const int MostCopies = 4;

    private readonly List<Copy> _copies = [];

    // Every write in its order, with the position it returned.
    private readonly List<LatticePosition> _writes = [];

    private Random _random = null!;

    private HeldEngineCallback? _hold;

    private ReloadStepEnum _holdAt;

    private int _reloads;

    private int _succeeded;

    private int _refused;

    private int _wentOn;

    private int _lostLoads;

    public static TheoryData<int> Seeds => [.. Enumerable.Range(FirstSeed, Runs)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task A_wait_succeeds_only_on_a_copy_that_holds_its_write_wherever_the_child_loads_again(int seed)
    {
        _random = new Random(seed);
        var memory = new CountingNativeAllocator();
        _copies.Add(new Copy(new ControlledProvider(), []));
        try
        {
            await OpenAsync(_copies[0]);
            await WriteAsync(_copies[0], _copies[0].Master!);
            await using var link = ReturningLink.Start(_copies[0].Master!.ListenUri!);
            await using var child = await Returning.OpenChildAsync(link, new EngineTestInputs { Allocator = memory, AtReloadStep = Reached });
            var at = _copies[0];
            for (var move = 1; move <= Moves; move++)
            {
                await ChangeAsync(at, child);
                at = await MoveAsync(link, child, at, $"seed {seed}, move {move}");
            }

            await child.CloseAsync().AsTask().WaitAsync(Bound);
            memory.ExpectEverythingReturned();
        }
        finally
        {
            foreach (var copy in _copies.Where(copy => copy.Master is not null))
            {
                await copy.Master!.DisposeAsync();
            }

            output.WriteLine($"seed {seed}: {_writes.Count} writes, {_reloads} reloads, {_lostLoads} loads lost on the way; {_succeeded} waits succeeded, {_refused} were refused, {_wentOn} went on.");
        }
    }

    // Writes on the copies, through the child as well, a new copy, and masters that open again.
    private async Task ChangeAsync(Copy at, EngineDatabase child)
    {
        for (var count = _random.Next(1, 5); count > 0; count--)
        {
            var copy = _copies[_random.Next(_copies.Count)];
            switch (_random.Next(6))
            {
                case 0 when _copies.Count < MostCopies:
                    var next = new Copy(copy.Provider.Copy(), [.. copy.Writes]);
                    _copies.Add(next);
                    await OpenAsync(next);
                    break;
                case 1 when copy != at:
                    await copy.Master!.DisposeAsync();
                    await OpenAsync(copy);
                    break;
                default:
                    await WriteAsync(copy, copy == at && _random.Next(2) == 0 ? child : copy.Master!);
                    break;
            }
        }

        await Returning.FollowsAtAsync(child, at.Master!.Position);
    }

    // The child loses its master and finds the next one, which can go away as well while the child loads from it.
    private async Task<Copy> MoveAsync(ReturningLink link, EngineDatabase child, Copy from, string run)
    {
        using var stop = new CancellationTokenSource();
        var before = Begin(child, stop.Token);
        ExpectAtTheCall(before, from, run);
        var passed = new List<Copy>();
        var passes = 0;
        var next = _copies[_random.Next(_copies.Count)];
        using var held = new HeldEngineCallback();
        _holdAt = (ReloadStepEnum)_random.Next((int)ReloadStepEnum.Marked, (int)ReloadStepEnum.Published + 1);
        Volatile.Write(ref _hold, held);
        await LeadAsync(link, next);
        List<Wait> during = [];

        // The child reaches the step, or it did not have to load again.
        await Eventually.HoldsAsync(() => Volatile.Read(ref _hold) is null || Returning.FollowsAt(child, next.Master!.Position),
            () => $"{run}: the child does not reach {next.Master!.Position}: {Returning.Describe(child)}.");
        if (Interlocked.Exchange(ref _hold, null) is null)
        {
            await held.ReachedAsync();
            during = Begin(child, stop.Token);
            Assert.All(during, wait => Assert.False(wait.Task.IsCompletedSuccessfully, $"{run}: a wait for {wait.Position} succeeded at {_holdAt}, before the child was Ready."));
            if (_random.Next(3) == 0)
            {
                passed.Add(next);
                _lostLoads++;
                next = _copies[_random.Next(_copies.Count)];
                passes = link.Passes.Count + 1;
                link.LeadTo(next.Master!.ListenUri!);
                link.Cut();
            }
        }

        held.Release();
        await link.PassAsync(Math.Max(1, passes));
        await Returning.FollowsAtAsync(child, next.Master!.Position);
        Assert.Equal(KeysOf(next), Returning.KeysOf(child));
        await ExpectAsync(before.Where(wait => !wait.HasEnded).Concat(during), next, passed, run);
        var after = Begin(child, stop.Token);
        ExpectAtTheCall(after, next, run);
        await stop.CancelAsync();
        foreach (var wait in before.Concat(during).Concat(after))
        {
            await wait.Task.WaitAsync(Bound).ContinueWith(_ => { }, TaskScheduler.Default);
        }

        return next;
    }

    // The connection the child has ends, and it makes another one.
    private static async Task LeadAsync(ReturningLink link, Copy next)
    {
        var passes = link.Passes.Count;
        link.LeadTo(next.Master!.ListenUri!);
        link.Cut();
        await link.PassAsync(passes + 1);
    }

    // On a child that follows a copy, a wait is done at the call when the copy holds its write, and never otherwise.
    private void ExpectAtTheCall(List<Wait> waits, Copy copy, string run)
    {
        foreach (var wait in waits)
        {
            // One the child knows to be of an ended leadership is refused here, whatever the next copy holds.
            wait.HasEnded = wait.Task.IsCompleted;
            var isDone = wait.Task.IsCompletedSuccessfully;
            Assert.True(isDone == copy.Writes.Contains(wait.Write),
                $"{run}: a wait for {wait.Position} {(isDone ? "succeeded" : $"is {wait.Task.Status}")} at {copy.Master!.Position}, which {(isDone ? "lacks" : "holds")} its write.");
            Assert.True(isDone || !wait.HasEnded || wait.Task.Exception?.InnerException is LatticeException { Error: LatticeErrorEnum.HistoryMismatch },
                $"{run}: a wait for {wait.Position} ended at {copy.Master!.Position} with {wait.Task.Exception?.InnerException?.Message}");
        }
    }

    // Waits that began before the child was Ready with the copy it has now.
    private async Task ExpectAsync(IEnumerable<Wait> waits, Copy now, List<Copy> passed, string run)
    {
        foreach (var wait in waits)
        {
            var isHeld = now.Writes.Contains(wait.Write);

            // A load that was lost on the way decides as well: with its leaderships, or as one that was Ready for a moment.
            var mayBeRefused = !isHeld || passed.Any(copy => !copy.Writes.Contains(wait.Write));
            var maySucceed = isHeld || passed.Any(copy => copy.Writes.Contains(wait.Write));
            if (isHeld)
            {
                await Task.WhenAny(wait.Task, Task.Delay(Bound));
                Assert.True(wait.Task.IsCompleted, $"{run}: a wait for {wait.Position} goes on at {now.Master!.Position}, which holds its write.");
            }

            if (wait.Task.IsCompletedSuccessfully)
            {
                Assert.True(maySucceed, $"{run}: a wait for {wait.Position} succeeded at {now.Master!.Position}, which lacks its write.");
                _succeeded++;
            }
            else if (wait.Task.IsCompleted)
            {
                var failure = Assert.IsType<LatticeException>(wait.Task.Exception?.InnerException);
                Assert.True(mayBeRefused && failure.Error == LatticeErrorEnum.HistoryMismatch,
                    $"{run}: a wait for {wait.Position} ended at {now.Master!.Position} with {failure.Error}: {failure.Message}");
                _refused++;
            }
            else
            {
                _wentOn++;
            }
        }
    }

    // One wait for each position given out so far.
    private List<Wait> Begin(EngineDatabase child, CancellationToken stop) =>
        [.. _writes.Select((position, write) => new Wait(write, position, child.WaitForPositionAsync(position, ReplicationNodes.BeyondTheBound, stop).AsTask()))];

    private async Task WriteAsync(Copy copy, EngineDatabase node)
    {
        var position = (await Returning.InsertAsync(node, _writes.Count).WaitAsync(Bound)).Position;
        copy.Writes.Add(_writes.Count);
        _writes.Add(position);
    }

    private static async Task OpenAsync(Copy copy) => copy.Master = await FailoverNodes.OpenMasterAsync(copy.Provider);

    // Each write inserted the piece of its number.
    private static long[] KeysOf(Copy copy) => [.. copy.Writes.Select(write => (long)write).Order()];

    private void Reached(ReloadStepEnum step)
    {
        if (step == ReloadStepEnum.Published)
        {
            Interlocked.Increment(ref _reloads);
        }

        if (step == _holdAt)
        {
            Interlocked.Exchange(ref _hold, null)?.Hold();
        }
    }

    private static int Number(string name, int otherwise) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var given) ? given : otherwise;

    // A copy of the database, the numbers of the writes it holds, and its master.
    private sealed class Copy(ControlledProvider provider, HashSet<int> writes)
    {
        public ControlledProvider Provider { get; } = provider;

        public HashSet<int> Writes { get; } = writes;

        public EngineDatabase? Master { get; set; }
    }

    private sealed record Wait(int Write, LatticePosition Position, Task Task)
    {
        // Whether it was decided at the call.
        public bool HasEnded { get; set; }
    }
}
