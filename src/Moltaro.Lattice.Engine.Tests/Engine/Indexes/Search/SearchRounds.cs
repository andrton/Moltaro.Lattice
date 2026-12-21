namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search;

// Counts the rounds of a step of a search by the timestamps it takes for the time limit of a read
// (EngineTestInputs.ReadTimestamps): one as the step starts, one as it ends, and one in each round once it
// has entered the protection of reads (Entities.ReadLimits), an empty round included. Only the thread that
// runs Count counts. The time it gives never moves, so the limit is never reached.
internal sealed class SearchRounds
{
    private int _thread;

    private int _readings;

    // The source to give the database.
    public Func<long> Timestamps => Read;

    // The timestamps the search that Count runs has taken so far.
    public int Readings => Volatile.Read(ref _readings);

    // Runs the search on this thread and counts its timestamps from zero.
    public T Count<T>(Func<T> search)
    {
        Volatile.Write(ref _readings, 0);
        Volatile.Write(ref _thread, Environment.CurrentManagedThreadId);

        try
        {
            return search();
        }
        finally
        {
            Volatile.Write(ref _thread, 0);
        }
    }

    private long Read()
    {
        if (Environment.CurrentManagedThreadId == Volatile.Read(ref _thread))
        {
            Interlocked.Increment(ref _readings);
        }

        return 0;
    }
}
