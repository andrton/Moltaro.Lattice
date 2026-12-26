namespace Moltaro.Lattice.Engine.Children;

// The place of a waiter in the line of memory of a master (LoadTurns): a lower rank goes ahead, and waiters of
// one rank keep the order of their joins.
internal enum MemoryRankEnum
{
    // A running load that needs more of its copy buffer: it goes on before anything new starts.
    RunningLoad = 1,

    // What the connection of a Ready child needs: a piece of a forwarded request, or its buffers when the child comes back.
    Piece = 2,

    // A load that waits for the memory of its turn.
    Load = 3,
}
