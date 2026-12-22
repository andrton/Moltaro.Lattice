using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine;

// Counts the rounds of a read by the timestamps it takes for the time limit of a read
// (EngineTestInputs.ReadTimestamps): a step of an enumeration or of a search takes one as it starts, one as it
// ends, and one in each round once it has entered the protection of reads (Entities.ReadLimits), an empty round
// included. Only the thread that runs Count counts. The time it gives never moves, so the limit is never reached.
internal sealed class ReadRounds
{
    private int _thread;

    private int _readings;

    // The source to give the database.
    public Func<long> Timestamps => Read;

    // The timestamps the read that Count runs has taken so far.
    public int Readings => Volatile.Read(ref _readings);

    // A MemoryOnly master of the schema whose reads take their timestamps from these rounds, under a time limit
    // they never reach; its primary indexes hash with the seed given, or with one of its own.
    public async Task<EngineDatabase> OpenAsync(LatticeSchema schema, ulong? indexSeed = null)
    {
        var database = EngineDatabase.Create(
            new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
                Schema = schema,
                ReadTimeLimit = TimeSpan.FromDays(1),
            },
            new EngineTestInputs { ReadTimestamps = Timestamps, IndexSeed = indexSeed });

        await database.OpenAsync();

        return database;
    }

    // Runs the read on this thread and counts its timestamps from zero.
    public T Count<T>(Func<T> read)
    {
        Volatile.Write(ref _readings, 0);
        Volatile.Write(ref _thread, Environment.CurrentManagedThreadId);

        try
        {
            return read();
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
