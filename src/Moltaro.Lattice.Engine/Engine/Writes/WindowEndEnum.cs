namespace Moltaro.Lattice.Engine.Writes;

// How a window of the store ends (StoreRecovery).
internal enum WindowEndEnum
{
    // This session leads its store.
    Confirmed = 1,

    // The store answered that it does not confirm what it is sent: nobody has taken it, and it may confirm later.
    NotConfirming = 2,

    // Another master has taken the store.
    Taken = 3,

    // The store gave no such answer until the end, or the master closes.
    NotReached = 4,
}
