using System.Buffers;
using System.Buffers.Binary;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Replication.Transactions;

// Puts the transactions a child receives together from their Transaction frames (TransactionFormat), one at a time,
// checks each frame before any of it is used, and hands out each whole; one of several frames is collected in a
// TransferBuffer charged to the child (docs/design/milestone-1-engine-contract.md, "Assembly"). One thread at a time
// uses an assembler: the task that receives on the connection.
internal sealed class TransactionAssembler(long largest, MemoryBudget budget) : IDisposable
{
    // The pieces the buffer of an idle connection keeps, 256 KiB (docs/design/milestone-1-engine-contract.md,
    // "Assembly"); the pieces beyond are returned with their charge (Trim, ReturnIdlePieces).
    public const int KeptPieces = 4;

    private readonly TransferBuffer _large = new(budget);

    // The transaction in progress: its sequence, the number of its effects, and its effects, whose bytes are
    // still to arrive.
    private ulong _sequence;

    private uint _effectCount;

    private AnnouncedBody _effects;

    // Whether a transaction is in progress: the next frame continues it, rather than beginning one.
    public bool InProgress => _effects.InProgress;

    // Reads one Transaction frame (see the class): complete with the sequence, the number of effects and the
    // effects of the transaction it completes; not complete while the transaction needs more frames. Returns
    // the limit that refused the frame, which then changes nothing, or null. The tests of the engine
    // observe each attempt at a frame before anything of it is taken (beforeAttempt), with the frames of the
    // transaction received before it; expected is the sequence that comes next.
    public LatticeLimitEnum? Accept(in ReceivedFrame frame, out bool complete, out ulong sequence, out uint effectCount,
        out ReadOnlySequence<byte> effects, Action<ulong, int>? beforeAttempt = null, int receivedFrames = 0, ulong? expected = null)
    {
        var payload = frame.Payload;
        var progress = _effects;
        if (progress.InProgress)
        {
            sequence = _sequence;
            effectCount = _effectCount;
            var finished = progress.Continue(frame, payload.Length, "transaction", sequence);
            beforeAttempt?.Invoke(sequence, receivedFrames);
            try
            {
                _large.PrepareAppend(payload.Length);
            }
            catch (BudgetRefusedException exception)
            {
                complete = false;
                effects = default;
                return exception.Limit;
            }

            _large.Write(payload.Span);
            _effects = progress;
            complete = finished;
            effects = finished ? _large.Sequence : default;
            return null;
        }

        if (payload.Length < TransactionFormat.HeaderSize)
        {
            throw Protocol.Invalid($"A Transaction frame of {payload.Length} bytes is shorter than the start of a transaction.");
        }

        sequence = BinaryPrimitives.ReadUInt64LittleEndian(payload.Span);
        if (expected is { } next && sequence != next)
        {
            throw Protocol.Invalid($"The master sent the transaction {sequence} where {next} was expected: a transaction is missing or repeated.");
        }

        var announced = BinaryPrimitives.ReadUInt64LittleEndian(payload.Span[sizeof(ulong)..]);
        effectCount = TransactionFormat.ReadEffectCount(payload.Span);
        var bytes = payload[TransactionFormat.HeaderSize..];
        if (announced == 0)
        {
            throw Protocol.Invalid($"The transaction {sequence} announces no effect.");
        }

        // The applier reserves its estimate from the number before it reads the effects, so a number the
        // length cannot carry is refused here, before anything is reserved for it.
        if ((ulong)effectCount * (ulong)TransactionFormat.SmallestEffectSize > announced)
        {
            throw Protocol.Invalid($"The transaction {sequence} states {effectCount} effects, more than its {announced} bytes of effects can carry.");
        }

        complete = progress.Begin(frame, announced, (ulong)bytes.Length, "transaction", sequence);
        beforeAttempt?.Invoke(sequence, receivedFrames);
        if (announced > (ulong)largest)
        {
            complete = false;
            effects = default;
            return LatticeLimitEnum.Memory;
        }

        if (complete)
        {
            effects = new ReadOnlySequence<byte>(bytes);
            return null;
        }

        try
        {
            _large.PrepareAppend(bytes.Length, fromStart: true);
        }
        catch (BudgetRefusedException exception)
        {
            effects = default;
            return exception.Limit;
        }

        _large.Clear();
        _large.Write(bytes.Span);
        _sequence = sequence;
        _effectCount = effectCount;
        _effects = progress;
        effects = default;
        return null;
    }

    // Forgets the transaction handed out, once it is applied; the buffer keeps its pieces for the next one. The end of the
    // connection disposes the assembler instead.
    public void Reset()
    {
        _large.Clear();
        _effects.Reset();
    }

    // Once no more of the stream has arrived, between two transactions: the buffer keeps KeptPieces of its pieces, so
    // that a stream of transactions of several frames reuses its pieces and a connection at rest keeps no more.
    public void Trim()
    {
        if (_large.Length == 0)
        {
            _large.LetGoBeyond(KeptPieces);
        }
    }

    // Before the child waits for memory: the buffer lets go of the pieces beyond KeptPieces that no transaction holds.
    public void ReturnIdlePieces() => _large.LetGoBeyond(KeptPieces);

    // Adds the pieces of the buffer of transactions of several frames.
    public void ReportHeld(List<HeldArray> held) => _large.ReportHeld(held);

    // For the tests of the engine: the buffer of transactions of several frames.
    internal TransferBuffer Large => _large;

    // Releases the pieces, when the connection has ended.
    public void Dispose() => _large.Dispose();
}
