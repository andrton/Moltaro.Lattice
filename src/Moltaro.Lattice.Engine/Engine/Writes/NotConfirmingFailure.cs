namespace Moltaro.Lattice.Engine.Writes;

// What a caller gets when the store answers and does not confirm what it is sent. Each caller gets a failure of its own,
// which carries its operation ID; the inner exception is the last answer of the store.
internal static class NotConfirmingFailure
{
    private const string Cause = "The store answers and does not confirm what it is sent.";

    private const string LookAt = "Its synchronous standby may be away, or an instance that is opening the store may hold it: " +
        "look at the inner exception, which is the last answer of the store. The master goes on once the store confirms.";

    // For a call the store has nothing of.
    public static LatticeException OfNewCall(Exception? answer) =>
        new(LatticeErrorEnum.Unavailable, $"{Cause} Nothing of this call was applied, and nothing of it will be. {LookAt}", answer);

    // For a call whose ID an earlier call may have used: its receipt could not be looked up.
    public static LatticeException OfRepeat(Exception? answer) =>
        new(LatticeErrorEnum.Unavailable,
            $"{Cause} This call was not executed, but an earlier call may have run under its ID. Send it again under the same ID to learn it. {LookAt}", answer);

    // For the caller of a write that was sent.
    public static LatticeException OfSentWrite(Exception? answer) =>
        new(LatticeErrorEnum.IndeterminateOutcome,
            $"{Cause} It may hold this write. Send it again under the same ID, or ask for the status of the ID, to learn the outcome. {LookAt}", answer);

    // For a call that waited for the outcome of a sent write, which the store does not hold.
    public static LatticeException OfAbsentWrite() =>
        new(LatticeErrorEnum.Unavailable,
            "The store confirms again and does not hold the write. Nothing of it was applied, and it can be sent again under the same ID.");
}
