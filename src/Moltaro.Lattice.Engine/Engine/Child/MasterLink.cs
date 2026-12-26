using System.Buffers;
using Moltaro.Lattice.Engine.Child.Loading;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Replication.Transactions;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Child;

// One connection of a child to its master, once the master has accepted it (MasterConnector): the load over it, if the child
// loads, and then the frames of the child, which one task sends (Forwarding.ChildSender), while another receives
// (Following.Follower). docs/design/milestone-1-engine-contract.md, "Replication transport and initial loading".
internal sealed class MasterLink : IDisposable
{
    private readonly FrameConnection _connection;

    // After the load the follower controls receive deadlines and its sender
    // controls admission of each send on this connection.
    internal FrameConnection Connection => _connection;

    private readonly TimeSpan _openTimeout;
    private readonly TimeProvider _time;
    private readonly MemoryBudget _budget;
    private readonly Action? _beforeRead;
    private readonly long _accepted;

    public MasterLink(FrameConnection connection, HelloBody master, TimeSpan openTimeout, TimeProvider time, MemoryBudget budget,
        Action? beforeRead)
    {
        _connection = connection;
        Master = master;
        _openTimeout = openTimeout;
        _time = time;
        _budget = budget;
        _beforeRead = beforeRead;
        _accepted = time.GetTimestamp();
    }

    // The Hello of the master: its database, its history and the fingerprint of its schema.
    public HelloBody Master { get; }

    // How long ago the master accepted the child over it, on the clock of the pauses between two attempts.
    public TimeSpan Age => _time.GetElapsedTime(_accepted);

    // The reading of the open, for one step of it: the next byte from the master within OpenTimeout, on the clock of
    // delivery, counted only while the child waits for bytes, so that a load that keeps arriving is not ended by it.
    public ReadProgress OpenReading(CancellationToken cancellationToken) =>
        new(_time, _openTimeout, cancellationToken, _beforeRead);

    // The first frame of a load, whose arrival says that the master sends it. It stands until the next receive.
    public async Task<ReceivedFrame> ReceiveFirstAsync(CancellationToken cancellationToken)
    {
        await using var reading = OpenReading(cancellationToken);

        return CheckOfSchema(await _connection.ReceiveAsync(reading, cancellationToken).ConfigureAwait(false));
    }

    // Receives the first part of the load, which begins with the frame given: the schema of the master and the count of
    // roots of each of its entity types (Replication.Load.SchemaTransfer). Schema bytes beyond the memory the child may
    // take for its database cannot be held: Unavailable with the reason.
    public async Task<(LatticeSchema Schema, long[] Counts)> ReceiveSchemaAsync(ReceivedFrame first, long memoryLimit, CancellationToken cancellationToken)
    {
        await using var reading = OpenReading(cancellationToken);
        using var bytes = new TransferBuffer(_budget);
        var frame = first;

        while (true)
        {
            if (bytes.Length + frame.Payload.Length > memoryLimit)
            {
                throw BudgetRefusedException.Explained($"The schema of the master takes more than the memory limit of this child, {memoryLimit} bytes: the child cannot hold the database of its master.");
            }

            bytes.Write(frame.Payload.Span);

            if (frame.EndsABody)
            {
                return SchemaTransfer.Read(bytes.Sequence);
            }

            frame = CheckOfSchema(await _connection.ReceiveAsync(reading, cancellationToken).ConfigureAwait(false));
        }
    }

    private static ReceivedFrame CheckOfSchema(ReceivedFrame frame) =>
        frame.Kind == FrameKindEnum.Schema
            ? frame
            : throw Protocol.Invalid($"The master sent a {frame.Kind} frame where the schema comes.");

    // Receives the roots and places each as soon as it is whole, until LoadEnd, ends the load with it
    // (RootPlacement.End) and returns it. A root announced beyond the memory the child may take for its
    // database cannot be held: Unavailable with the reason.
    public async Task<LoadEndBody> ReceiveRootsAsync(RootPlacement placement, long memoryLimit, CancellationToken cancellationToken)
    {
        await using var reading = OpenReading(cancellationToken);
        using var assembler = new RootAssembler(memoryLimit, _budget);
        var completed = new List<ReadOnlySequence<byte>>();

        try
        {
            while (true)
            {
                var frame = await _connection.ReceiveAsync(reading, cancellationToken).ConfigureAwait(false);

                switch (frame.Kind)
                {
                    case FrameKindEnum.Blocks:
                        assembler.Accept(frame, completed);

                        foreach (var root in completed)
                        {
                            placement.Place(root);
                        }

                        completed.Clear();
                        break;

                    case FrameKindEnum.LoadEnd when !assembler.InProgress:
                        var end = LoadEndBody.Read(frame.Payload.Span);

                        placement.End(end);

                        return end;

                    default:
                        throw new LatticeException(LatticeErrorEnum.ValidationFailed, $"The master sent a {frame.Kind} frame in the middle of the roots of its load.");
                }
            }
        }
        finally
        {
            completed.Clear();
        }
    }

    // After the load, for the one task that sends on the connection (Forwarding.ChildSender): adds an
    // Applied, which tells the master that the child has applied everything it received up to the
    // sequence, to the frames waiting to be sent.
    public void AddApplied(ulong sequence)
    {
        Span<byte> payload = stackalloc byte[Protocol.AppliedPayloadSize];

        TransactionFormat.WriteApplied(payload, sequence);
        _connection.Add(FrameKindEnum.Applied, 0, payload);
    }

    // The same, for one frame of a forwarded write, the last one marked.
    public void AddRequest(ulong correlationId, OutgoingMessage request, int index) =>
        request.AddFrame(_connection, FrameKindEnum.WriteRequest, correlationId, index);

    // Ends the connection in order, for a child that closes or is faulted: the master then holds nothing for it.
    public void Dispose() => _connection.Dispose();

    // Ends it by a reset, for a child that comes back: the master keeps what the child has not confirmed
    // (Delivery.DeliveryTail.Leave).
    public void Reset() => _connection.Reset();

    // Releases the buffers of the connection, once the loops that use them have ended.
    public void ReleaseBacking() => _connection.ReleaseBacking();

    // Adds the buffers of the connection, for the inspection of the tests (EngineDatabase.InspectHeld).
    public void ReportHeld(List<HeldArray> held) => _connection.ReportHeld(held);
}
