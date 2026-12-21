namespace Moltaro.Lattice.TestSupport.Persistence;

// What a test that calls a session itself gives it to report progress: the test keeps no deadline of its own
// that progress would move (ILatticePersistenceSession.CommitAsync).
internal static class ProgressReports
{
    public static readonly Action Ignored = static () => { };
}
