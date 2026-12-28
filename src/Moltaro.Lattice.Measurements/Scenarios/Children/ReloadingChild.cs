using System.Diagnostics;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Engine.Child.Following;

namespace Moltaro.Lattice.Measurements.Scenarios.Children;

// A child of the master of a scenario, open from its making to its Dispose, that notes when it reaches each step of a load
// that it does again.
internal sealed class ReloadingChild : IDisposable
{
    private readonly long[] _reached = new long[(int)ReloadStepEnum.Refused + 1];

    private int _loads;

    public ReloadingChild(LatticeDatabaseOptions options)
    {
        Database = EngineDatabase.Create(options, new EngineTestInputs { AtReloadStep = Note });
        var started = Stopwatch.GetTimestamp();
        Database.OpenAsync().AsTask().GetAwaiter().GetResult();
        FirstOpen = Stopwatch.GetElapsedTime(started);
    }

    public EngineDatabase Database { get; }

    public TimeSpan FirstOpen { get; }

    // The loads after the one of the open.
    public int Loads => Volatile.Read(ref _loads);

    // From when the child stopped serving the data of the load before its last one until it had the new data.
    public TimeSpan WithoutData => Stopwatch.GetElapsedTime(At(ReloadStepEnum.Marked), At(ReloadStepEnum.Published));

    public bool IsCurrent(ulong published) =>
        Database.GetLocalStatus() is { State: LatticeDatabaseStateEnum.Ready, Position: { } position } && position.Sequence >= published;

    // Of a child that is back from it.
    public ReloadTimes LastLoad(long lost, long ready) => new(
        Stopwatch.GetElapsedTime(lost, At(ReloadStepEnum.Marked)),
        Stopwatch.GetElapsedTime(At(ReloadStepEnum.Marked), At(ReloadStepEnum.Swept)),
        Stopwatch.GetElapsedTime(At(ReloadStepEnum.Swept), At(ReloadStepEnum.Freed)),
        Stopwatch.GetElapsedTime(At(ReloadStepEnum.Freed), At(ReloadStepEnum.CaughtUp)),
        Stopwatch.GetElapsedTime(At(ReloadStepEnum.CaughtUp), ready));

    public void Dispose() => Database.Dispose();

    private long At(ReloadStepEnum step) => Volatile.Read(ref _reached[(int)step]);

    private void Note(ReloadStepEnum step)
    {
        Volatile.Write(ref _reached[(int)step], Stopwatch.GetTimestamp());

        if (step == ReloadStepEnum.Published)
        {
            Interlocked.Increment(ref _loads);
        }
    }
}
