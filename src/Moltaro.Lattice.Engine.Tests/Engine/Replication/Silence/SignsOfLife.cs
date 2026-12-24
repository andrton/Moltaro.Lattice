namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;

// The clock of the signs of life of one child, which only the test moves, and a note of its last send. The interval
// counts from a send only once the child has looked at the clock after it, and a jump of the clock between its last look
// and the timer it sets then would add to the interval. A timer due an interval from now shows neither: it can be the
// one from before the send. So a test waits for a look after the send and until the child looks no more.
internal sealed class SignsOfLife
{
    // The looks at the clock (ControlledTime.LookCount) when the last send was admitted; -1 before the first send.
    private int _looksAtLastSend = -1;

    public ControlledTime Time { get; } = new();

    // For EngineTestInputs.BeforeChildSendAdmission of the child.
    public void Sending(ReadOnlyMemory<byte> bytes) => Volatile.Write(ref _looksAtLastSend, Time.LookCount);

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
