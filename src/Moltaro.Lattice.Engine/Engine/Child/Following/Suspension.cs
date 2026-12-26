namespace Moltaro.Lattice.Engine.Child.Following;

// One hold on the application of a child, from Suspensions.Suspend to its Dispose, which resumes it once no
// other hold is left. Disposing it twice, or after the close of the child, does nothing.
internal sealed class Suspension(Suspensions suspensions) : IDisposable
{
    private Suspensions? _suspensions = suspensions;

    public void Dispose() => Interlocked.Exchange(ref _suspensions, null)?.Resume();
}
