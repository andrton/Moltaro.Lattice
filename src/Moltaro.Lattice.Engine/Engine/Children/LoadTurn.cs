namespace Moltaro.Lattice.Engine.Children;

// The place of one connection among the turns of its master (LoadTurns), from its Hello until it ends
// its capture or its connection. Dispose frees the turn, grants the head of the line and wakes the others.
internal sealed class LoadTurn : IDisposable
{
    // True when the turn is granted, false when a turn freed for another connection and this one still
    // waits. TimeoutException at the master's OpenTimeout, counted from the later of the join and the last
    // freed turn; OperationCanceledException for the token.
    public Task<bool> WaitAsync(CancellationToken cancellationToken) => throw new NotSupportedException(LoadTurns.NotBuilt);

    // For the holder of a turn: reserves the bytes of its load, and while the budget cannot hold them waits
    // for released memory, one load at a time, oldest first, never by polling. TimeoutException at the
    // master's OpenTimeout; OperationCanceledException for the token.
    public Task ReserveAsync(long bytes, CancellationToken cancellationToken) => throw new NotSupportedException(LoadTurns.NotBuilt);

    public void Dispose() => throw new NotSupportedException(LoadTurns.NotBuilt);
}
