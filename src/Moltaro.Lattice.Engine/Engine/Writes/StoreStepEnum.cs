namespace Moltaro.Lattice.Engine.Writes;

// The step of a commit of DurableStore: sending the transaction, settling an unknown outcome by the receipt
// of its first operation, or taking the leadership back after a failure.
internal enum StoreStepEnum
{
    Send = 1,
    Settle = 2,
    Recover = 3,
}
