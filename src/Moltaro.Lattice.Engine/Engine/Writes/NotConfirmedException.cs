namespace Moltaro.Lattice.Engine.Writes;

// The end of a call of DurableStore whose window ended while the store answered and did not confirm, and of which nothing can
// be in the store; the inner exception is the last answer. It never leaves the coordinator: each caller gets a failure of its
// own, which says what became of its call (NotConfirmingFailure).
internal sealed class NotConfirmedException(Exception? answer)
    : LatticeException(LatticeErrorEnum.Unavailable, "The store answers and does not confirm.", answer);
