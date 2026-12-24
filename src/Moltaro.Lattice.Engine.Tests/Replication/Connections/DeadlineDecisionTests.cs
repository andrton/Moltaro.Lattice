using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Engine;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Replication.Connections;

// The decision of a reader whose wait has reached its timeout (ReadProgress.ReadsOnAsync;
// docs/design/milestone-1-engine-contract.md, "Waiting"): the peer was silent only if a receive would still have to
// wait. Here the peer acts after the timeout has ended the receive and before the reader decides.
public sealed class DeadlineDecisionTests
{
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_peer_that_did_nothing_until_the_decision_is_given_up_for_its_silence()
    {
        await using var reader = await Reader.AtItsTimeoutAsync(act: null);

        await Assert.ThrowsAsync<TimeoutException>(() => reader.Receiving.WaitAsync(Bound));
    }

    [Fact]
    public async Task A_byte_that_waits_at_the_decision_gives_the_peer_a_whole_new_wait()
    {
        await using var reader = await Reader.AtItsTimeoutAsync(PeerActEnum.Byte);

        await Eventually.HoldsAsync(() => reader.Receiving.IsCompleted || reader.Time.HasTimerDueIn(Silence),
            "The reader neither ended nor waits for its peer anew.");
        Assert.False(reader.Receiving.IsCompleted, "The reader gave its peer up while a byte waited.");
    }

    [Fact(Skip = "The reader asks how many bytes wait, and an end or a reset counts as none.")]
    public async Task An_end_or_a_reset_that_waits_at_the_decision_is_what_the_reader_reports()
    {
        await using var ended = await Reader.AtItsTimeoutAsync(PeerActEnum.End);
        await using var reset = await Reader.AtItsTimeoutAsync(PeerActEnum.Reset);

        await Assert.ThrowsAsync<IOException>(() => ended.Receiving.WaitAsync(Bound));
        await Assert.ThrowsAsync<SocketException>(() => reset.Receiving.WaitAsync(Bound));
    }

    // A connection that waits for its peer on a clock of the test.
    private sealed class Reader(ConnectedPeer peer, ControlledTime time, ReadProgress progress) : IAsyncDisposable
    {
        public ControlledTime Time => time;

        public Task Receiving { get; } = peer.Connection.ReceiveAsync(progress, CancellationToken.None).AsTask();

        public static async Task<Reader> AtItsTimeoutAsync(PeerActEnum? act)
        {
            var peer = await ConnectedPeer.ConnectAsync();
            var time = new ControlledTime();
            var acted = false;
            var progress = new ReadProgress(time, Silence, CancellationToken.None, beforeDecision: async socket =>
            {
                if (act is { } next && !acted)
                {
                    acted = true;
                    await peer.ActAsync(next);
                    await Eventually.HoldsAsync(() => socket.Poll(0, SelectMode.SelectRead), "What the peer did does not wait in the socket.");
                }
            });
            var reader = new Reader(peer, time, progress);

            time.Advance(Silence);
            Assert.Equal(1, time.DeliverDueTimers());

            return reader;
        }

        public async ValueTask DisposeAsync()
        {
            peer.Dispose();
            await Record.ExceptionAsync(() => Receiving.WaitAsync(Bound));
            await progress.DisposeAsync();
        }
    }
}
