namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;

// The clock of the signs of life of one child, which only the test moves, and a note of its last send. A child has to look
// at the clock, or set a timer, after a send: a test that finds neither fails, also when the child set its timer before
// the send. A test then waits until the child looks no more, since a jump of the clock between its last look and the
// timer it sets then would add to the interval.
internal sealed class SignsOfLife
{
    // The looks at the clock (ControlledTime.LookCount) when the last send was admitted; -1 before the first send.
    private int _looksAtLastSend = -1;

    // The timers set (ControlledTime.ArmCount) when the last send was admitted.
    private int _armsAtLastSend = int.MaxValue;

    public ControlledTime Time { get; } = new();

    // For EngineTestInputs.BeforeChildSendAdmission of the child.
    public void Sending(ReadOnlyMemory<byte> bytes)
    {
        Volatile.Write(ref _armsAtLastSend, Time.ArmCount);
        Volatile.Write(ref _looksAtLastSend, Time.LookCount);
    }

    // The child has done all it does for its last send, and waits for more: only then does it set the timer again.
    public Task WaitsAfterTheLastSendAsync() =>
        Eventually.HoldsAsync(() => Time.ArmCount > Volatile.Read(ref _armsAtLastSend), "The child did not come to wait after its last send.");

    public Task CountFromTheLastSendAsync()
    {
        var before = -1;
        return Eventually.HoldsAsync(() =>
        {
            var looks = Time.LookCount;
            var still = looks == before;
            before = looks;
            var sent = Volatile.Read(ref _looksAtLastSend);
            return still && sent >= 0 && looks > sent && Time.ArmedTimers > 0;
        }, "The child does not wait for the end of an interval since its last send.");
    }
}
