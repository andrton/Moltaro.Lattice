using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Positions;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery.Breaker;

// Probes of the breaker, target A. A master checks each Applied when it arrives, against the one before it (R before the
// first) and against what was sent, and gives the tail only the newest of those received together, before the next
// request and whenever the next frame has to be read from the socket (docs/design/milestone-1-engine-contract.md, "The
// tail of the children"). The child is made by hand (LoadedPeer), so that the test chooses where its batches end; the
// master tells each sequence given to the tail (EngineTestInputs.BeforeMasterAcknowledgement) and each request frame.
public sealed class AppliedBatchProbes
{
    private const int Written = 5;

    private const int AppliedFrameBytes = WireFrame.HeaderSize + sizeof(ulong) + Protocol.CheckSize;

    // Each event of the master in its order: "ack N" for a sequence given to the tail, "request" for a request frame.
    private readonly List<string> _events = [];

    // The clock of delivery of the master, which OpenMasterAsync gives it.
    private readonly ControlledTime _delivery = new();

    private volatile bool _recording;

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(20)]
    [InlineData(AppliedFrameBytes - 1)]
    public async Task The_newest_of_a_batch_reaches_the_tail_before_the_rest_of_the_frame_after_it_arrives(int cut)
    {
        await using var master = await OpenMasterAsync();
        using var child = await ConnectAsync(master);
        var sequences = await WriteAsync(master, child);
        var bytes = AppliedBytes(child, sequences);
        var first = (4 * AppliedFrameBytes) + cut;

        await child.Peer.SendBytesAsync(bytes.AsMemory(0, first), completedFrames: 4);
        await Eventually.HoldsAsync(() => Acknowledged().LastOrDefault() == sequences[3],
            $"With {cut} bytes of the fifth Applied received, the tail was given {Format(Acknowledged())}, not the fourth, {sequences[3]}.");

        await child.Peer.SendBytesAsync(bytes.AsMemory(first), completedFrames: 1);
        await ReplicationNodes.WaitForAcknowledgementAsync(master);
        Assert.Equal(sequences[^1], Acknowledged()[^1]);
        Assert.All(Acknowledged(), sequence => Assert.Contains(sequence, sequences));
    }

    // The wrong Applied replaces the frame at the place given: one before R, one before the Applied ahead of it, or one
    // beyond what was sent. The connection ends and the tail is given nothing the child did not send before it.
    [Theory]
    [InlineData(0, WrongEnum.BeforeReadiness)]
    [InlineData(0, WrongEnum.BeyondSent)]
    [InlineData(2, WrongEnum.BeforeReadiness)]
    [InlineData(2, WrongEnum.BeforePrevious)]
    [InlineData(2, WrongEnum.BeyondSent)]
    [InlineData(Written - 1, WrongEnum.BeforeReadiness)]
    [InlineData(Written - 1, WrongEnum.BeforePrevious)]
    [InlineData(Written - 1, WrongEnum.BeyondSent)]
    public async Task A_wrong_Applied_anywhere_in_a_batch_ends_the_connection_and_the_tail_is_given_nothing_after_it(int place, WrongEnum wrong)
    {
        await using var master = await OpenMasterAsync();
        using var child = await ConnectAsync(master);
        var sequences = await WriteAsync(master, child);
        var batch = sequences.ToArray();
        batch[place] = wrong switch
        {
            WrongEnum.BeforeReadiness => 0,
            WrongEnum.BeforePrevious => batch[place - 1] - 1,
            _ => sequences[^1] + 1,
        };

        await child.Peer.SendBytesAsync(AppliedBytes(child, batch), batch.Length);

        await child.Peer.ReceiveUntilTheEndAsync();
        await LoadedPeer.ExpectNothingRegisteredAsync(master, _delivery);
        Assert.All(Acknowledged(), sequence => Assert.Contains(sequence, batch.Take(place)));
    }

    // Applied frames, two status lookups and an upsert in one send: each request finds the tail given the newest Applied
    // before it, the newest of all reaches the tail, and every request is answered.
    [Fact]
    public async Task Applied_frames_received_together_with_requests_reach_the_tail_before_each_request_and_the_newest_after_them()
    {
        await using var master = await OpenMasterAsync();
        using var child = await ConnectAsync(master);
        var s = await WriteAsync(master, child);
        var next = child.Peer.NextStreamSequence;
        var status = new byte[] { ForwardPayload.Status };
        var frames = new List<WireFrame>
        {
            Peer.AppliedFrame(s[0], next),
            child.RequestFrames(1, status).Single().WithStreamSequence(next + 1),
            Peer.AppliedFrame(s[1], next + 2),
            Peer.AppliedFrame(s[2], next + 3),
            child.RequestFrames(2, child.UpsertOfCode()).Single().WithStreamSequence(next + 4),
            Peer.AppliedFrame(s[3], next + 5),
            child.RequestFrames(3, status).Single().WithStreamSequence(next + 6),
            Peer.AppliedFrame(s[4], next + 7),
        };

        await child.Peer.SendBytesAsync(frames.SelectMany(frame => frame.Bytes).ToArray(), frames.Count);
        var unanswered = new HashSet<ulong> { 1, 2, 3 };
        await child.Peer.ReceiveUntilAsync(frame =>
            frame.Kind == FrameKindEnum.WriteReply && frame.EndsABody && unanswered.Remove(frame.CorrelationId) && unanswered.Count == 0);
        await Eventually.HoldsAsync(() => Acknowledged().LastOrDefault() == s[4], $"The tail was given {Format(Acknowledged())}, not the newest Applied, {s[4]}.");

        var events = Events();
        var requests = events.Select((name, index) => (name, index)).Where(item => item.name == "request").Select(item => item.index).ToArray();
        Assert.Equal(3, requests.Length);
        ExpectNewestBefore(events, requests[0], s[0]);
        ExpectNewestBefore(events, requests[1], s[2]);
        ExpectNewestBefore(events, requests[2], s[3]);
    }

    // A hand-made child that keeps sending batches of Applied of its readiness position, and reads nothing, while 16
    // writers write on a master with a pending limit of 256 KiB, loses its claim: the master ends its connection and
    // holds nothing more for it.
    [Fact]
    public async Task A_child_that_acknowledges_only_its_readiness_in_batches_under_16_writers_loses_its_claim_at_a_small_pending_limit()
    {
        await using var master = await DeliveryMaster.OpenAsync(limit: 256 * 1024);
        var handshake = await Handshake.RecordSettledAsync(master);
        using var child = await Peer.ConnectAsync(master.ListenUri!);
        await child.SendAsync(handshake.Hello);
        var load = await child.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);
        var readiness = LoadEndPayload.Of(load[^1]).End;

        using var stop = new CancellationTokenSource();
        var acknowledging = AcknowledgeUntilTheEndAsync(child, readiness, stop.Token);
        await LosesItsClaimUnderSixteenWritersAsync(master);
        await stop.CancelAsync();

        await acknowledging.WaitAsync(Bound);
        await child.ReceiveUntilTheEndAsync();
        await NothingRegistered.ExpectAsync(master, 1);
    }

    // A real child that applies nothing while 16 writers write on a master with a pending limit of 256 KiB loses its
    // claim, and no write waits for it.
    [Fact]
    public async Task A_child_that_applies_nothing_under_16_writers_loses_its_claim_at_a_small_pending_limit()
    {
        await using var master = await DeliveryMaster.OpenAsync(limit: 256 * 1024);

        // The relay passes one connection, so the child stays away once its master has given it up.
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address);

        using (child.SuspendApplying())
        {
            await LosesItsClaimUnderSixteenWritersAsync(master);
        }

        await NothingRegistered.ExpectAsync(master, 1);
    }

    // Upserts pieces of 4 KiB from 16 writers until the master holds no child any more, within the bound; every write
    // completes.
    private static async Task LosesItsClaimUnderSixteenWritersAsync(EngineDatabase master)
    {
        using var stop = new CancellationTokenSource();
        var writers = Enumerable.Range(0, 16).Select(writer => WriteUntilAsync(master, writer, stop.Token)).ToArray();
        var delivery = master.Parts!.Delivery;

        try
        {
            await Eventually.HoldsAsync(() =>
            {
                lock (delivery.Writes)
                {
                    return delivery.CursorCount == 0;
                }
            }, $"The child kept its claim with {master.Counters.PendingDeliveryBytes} bytes pending.");
        }
        finally
        {
            await stop.CancelAsync();
        }

        await Task.WhenAll(writers).WaitAsync(Bound);
    }

    public enum WrongEnum
    {
        BeforeReadiness,
        BeforePrevious,
        BeyondSent,
    }

    private Task<EngineDatabase> OpenMasterAsync() =>
        LoadedPeer.OpenMasterAsync(inputs: new EngineTestInputs
        {
            BeforeMasterAcknowledgement = sequence => Record($"ack {sequence}"),
            ObserveMasterRequestFrame = _ => Record("request"),
            DeliveryTime = _delivery,
        });

    // A hand-made child that has loaded the master and is its only child; the events are recorded from then on.
    private async Task<LoadedPeer> ConnectAsync(EngineDatabase master)
    {
        var child = await LoadedPeer.ConnectAsync(master);
        var delivery = master.Parts!.Delivery;

        await Eventually.HoldsAsync(() =>
        {
            lock (delivery.Writes)
            {
                return delivery.CursorCount == 1;
            }
        }, "The child of the handshake is still registered on the master.");

        _recording = true;
        return child;
    }

    // Writes records and returns the sequences of their transactions once the child has received them all.
    private static async Task<ulong[]> WriteAsync(EngineDatabase master, LoadedPeer child)
    {
        var set = master.Set("Marked");
        var sequences = new ulong[Written];

        for (var index = 0; index < Written; index++)
        {
            var written = await set.UpsertAsync(MarkedRoot.RecordOf(set.EntityType, $"record {index}")).AsTask().WaitAsync(Bound);

            sequences[index] = PositionSequence.Of(written.Position);
        }

        await child.Peer.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.Transaction && TransactionPayload.SequenceOf(frame) == sequences[^1]);
        return sequences;
    }

    // An Applied of each sequence, numbered from the next stream sequence of the child, in one array.
    private static byte[] AppliedBytes(LoadedPeer child, ulong[] sequences) =>
        [.. sequences.SelectMany((sequence, index) => Peer.AppliedFrame(sequence, child.Peer.NextStreamSequence + (ulong)index).Bytes)];

    // On a thread of the pool, since a write of the master may complete at once: at most 2,000 writes of 4 KiB, 8 MiB,
    // far beyond the pending limit, so that a claim kept too long does not fill the budget of the master.
    private static Task WriteUntilAsync(EngineDatabase master, int writer, CancellationToken stop) => Task.Run(async () =>
    {
        var pieces = master.Set<PieceSchema.Piece>();

        for (var id = (writer * 1_000_000L) + 1; id <= (writer * 1_000_000L) + 2_000 && !stop.IsCancellationRequested; id++)
        {
            await pieces.UpsertAsync(PieceSchema.Of(id, name: 8, data: 4 * 1024)).AsTask().WaitAsync(Bound);
        }
    });

    // Sends batches of Applied of the readiness position until the master ends the connection or the token ends.
    private static async Task AcknowledgeUntilTheEndAsync(Peer child, ulong readiness, CancellationToken stop)
    {
        var batch = Enumerable.Repeat(readiness, 64).ToArray();

        try
        {
            while (!stop.IsCancellationRequested)
            {
                await child.SendAppliedTogetherAsync(batch);
                await Task.Yield();
            }
        }
        catch (Exception exception) when (exception is System.Net.Sockets.SocketException or IOException or ObjectDisposedException)
        {
            // The master ended the connection.
        }
    }

    private static void ExpectNewestBefore(List<string> events, int request, ulong newest)
    {
        var before = events.Take(request).Where(name => name.StartsWith("ack ", StringComparison.Ordinal)).LastOrDefault();

        Assert.True(before == $"ack {newest}", $"Before the request frame at event {request} the tail was last given \"{before}\", not {newest}: {string.Join(", ", events)}.");
    }

    private void Record(string name)
    {
        if (!_recording)
        {
            return;
        }

        lock (_events)
        {
            _events.Add(name);
        }
    }

    private List<string> Events()
    {
        lock (_events)
        {
            return [.. _events];
        }
    }

    private List<ulong> Acknowledged() =>
        [.. Events().Where(name => name.StartsWith("ack ", StringComparison.Ordinal)).Select(name => ulong.Parse(name[4..], System.Globalization.CultureInfo.InvariantCulture))];

    private static string Format(List<ulong> sequences) => sequences.Count == 0 ? "nothing" : string.Join(", ", sequences);
}
