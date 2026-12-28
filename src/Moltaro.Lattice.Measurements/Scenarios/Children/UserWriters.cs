using Moltaro.Lattice.Measurements.Scenarios.Data;

namespace Moltaro.Lattice.Measurements.Scenarios.Children;

// Sixteen writers (UserWriter) that share one pace, from its making to its Dispose, each with users of its own, so that the
// pace is not bounded by what one thread submits. At a pace of zero each is a caller that awaits a write before the next; a
// pace has at least one change a second for each.
internal sealed class UserWriters : IDisposable
{
    private const int Count = 16;

    private readonly UserWriter[] _writers;

    public UserWriters(UserDatabase users, int rate) =>
        _writers = [.. Enumerable.Range(0, Count).Select(index => new UserWriter(users, (rate + index) / Count, index, Count))];

    // The changes whose writes have ended.
    public long Changes => _writers.Sum(writer => writer.Changes);

    public void Dispose()
    {
        foreach (var writer in _writers)
        {
            writer.Dispose();
        }
    }
}
