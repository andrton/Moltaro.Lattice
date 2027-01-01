using System.Collections.Concurrent;

namespace ApplicationTables;

// What the run counted. Fields, because they are added to from many threads.
internal sealed class StockCounters
{
    public long Grants;
    public long StaleAtGrant;
    public long Commits;
    public long OtherNodeBehindAtCommit;
    public long Conflicts;
    public long WrongRefusalsPrevented;
    public readonly ConcurrentDictionary<string, int> Failures = new();
}
