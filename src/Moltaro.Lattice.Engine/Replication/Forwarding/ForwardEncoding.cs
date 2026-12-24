using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Replication.Updates;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Replication.Forwarding;

// The bodies of a write forwarded through a child and of its reply
// (docs/design/milestone-1-engine-contract.md, "Replication transport and initial loading"). Every
// number is little-endian; a mark of presence is one byte, 0 or 1.
//
// Request: operation ID, the time its call has left, then the canonical single write or batch of
// RequestEncoding, or StatusKind for a status lookup, which ends there.
// Replies: 0 a new result, 1 a refusal, 2 a replay, 3 a status observation.
// The latter two repeat the ID so an earlier position is accepted only
// with evidence that belongs to the outstanding request.
//
// Each Read… refuses a body that is truncated, that goes on after its end, or that holds a value no write
// of the engine makes, with ValidationFailed, before anything of it is used.
internal static class ForwardEncoding
{
    // The kind of a write batch, the value after those of Access.WriteKindEnum.
    public const byte BatchKind = 4;

    // The kind of a status lookup, after those of a write and a batch: the first byte after the time left
    // tells it from a write.
    public const byte StatusKind = 6;

    // The fewest bytes a member of a batch takes: its kind, its type id, the mark of its revision and the
    // length of an empty String key, the shortest key; a delete has no root. A count of members above what
    // the rest of a body holds at this size is refused before anything is taken for the members, so that what
    // the master takes for a batch grows with the bytes received, not with what a peer announces.
    public const int SmallestMember = 1 + sizeof(uint) + 1 + sizeof(uint);

    public const int IdLength = 32;

    // The time a call has left when the sender of the child takes it, a duration in ticks of a TimeSpan
    // (Int64), lies in the head of every request right after its operation ID, so that the sender writes it
    // in place in the first frame (WriteTimeLeft).
    public const int TimeLeftLength = sizeof(long);

    public static void WriteRequestHead(IBufferWriter<byte> output, LatticeOperationId id)
    {
        WriteId(output, id);
        SkipTimeLeft(output);
    }

    public static void WriteStatusRequest(IBufferWriter<byte> output, LatticeOperationId id)
    {
        WriteRequestHead(output, id);
        output.GetSpan(1)[0] = StatusKind;
        output.Advance(1);
    }

    // At take: the time the call has left, written in place into the head of its complete request.
    public static void WriteTimeLeft(OutgoingMessage request, TimeSpan left) =>
        BinaryPrimitives.WriteInt64LittleEndian(request.BodyStart[IdLength..], left.Ticks);

    // The place of the time left in a head being written: a new request writes its head into its first frame,
    // whose first piece holds it whole (OutgoingMessage).
    private static void SkipTimeLeft(IBufferWriter<byte> output)
    {
        output.GetSpan(TimeLeftLength)[..TimeLeftLength].Clear();
        output.Advance(TimeLeftLength);
    }

    private static void WriteId(IBufferWriter<byte> output, LatticeOperationId id)
    {
        var span = output.GetSpan(IdLength);
        BinaryPrimitives.WriteUInt64LittleEndian(span, id.History);
        BinaryPrimitives.WriteInt64LittleEndian(span[8..], id.Generation);
        id.Value.TryWriteBytes(span[16..]);
        output.Advance(IdLength);
    }

    private static LatticeOperationId ReadId(ref SequenceReader<byte> body)
    {
        Span<byte> bytes = stackalloc byte[16];
        if (!body.TryReadLittleEndian(out long history) || !body.TryReadLittleEndian(out long generation) || !body.TryCopyTo(bytes))
        {
            throw Truncated("its operation ID");
        }

        body.Advance(bytes.Length);
        var id = new LatticeOperationId((ulong)history, generation, new Guid(bytes));
        return id.IsValid ? id : throw Protocol.Invalid("An operation ID is invalid.");
    }

    // The reader stands at the write after the head, or at the end of a status lookup.
    public static (LatticeOperationId Id, TimeSpan TimeLeft, bool Status) ReadRequestHead(ref SequenceReader<byte> body)
    {
        var id = ReadId(ref body);
        var left = ReadTimeLeft(ref body);
        if (body.TryPeek(out var kind) && kind == StatusKind)
        {
            body.Advance(1);
            ExpectEnd(body);
            return (id, left, true);
        }

        return (id, left, false);
    }

    // The time left of a request from the start of its body, which holds at least its ID and its time left: the
    // master reads it from what it has received when a piece of the request waits for memory.
    public static TimeSpan ReadTimeLeft(ReadOnlySequence<byte> start)
    {
        var reader = new SequenceReader<byte>(start);

        ReadId(ref reader);
        return ReadTimeLeft(ref reader);
    }

    // A child takes a call only before its SlowPeerTimeout has passed, which is at most one day.
    private static TimeSpan ReadTimeLeft(ref SequenceReader<byte> body)
    {
        if (!body.TryReadLittleEndian(out long ticks))
        {
            throw Truncated("the time its call has left");
        }

        var left = TimeSpan.FromTicks(ticks);
        return LatticeDatabaseOptions.IsFiniteTimeout(left) ? left : throw Protocol.Invalid($"A forwarded request has {left} left, not a time a child gives.");
    }

    // The head of a write batch, before its first member.
    public const int BatchHeadLength = 1 + sizeof(uint);

    public static void WriteBatchHead(IBufferWriter<byte> output, int count)
    {
        output.GetSpan(1)[0] = BatchKind;
        output.Advance(1);
        BinaryPrimitives.WriteUInt32LittleEndian(output.GetSpan(sizeof(uint)), (uint)count);
        output.Advance(sizeof(uint));
    }

    // The marks of what a write expects of the state of its entity, after its entity type: nothing; a revision,
    // two UInt64 values in the order the revision holds them; or an Int64 version (LatticeEntityType.Version).
    private const byte NoExpectation = 0;
    private const byte ExpectsRevision = 1;
    private const byte ExpectsInt64Version = 2;

    // The part of a write before its key.
    public static int MemberHeadLength(ExpectedState? expected) =>
        1 + sizeof(uint) + 1 + ExpectationLength(expected);

    public static void WriteMemberHead(IBufferWriter<byte> output, WriteKindEnum kind, uint typeId, ExpectedState? expected)
    {
        const int Most = 1 + sizeof(uint) + 1 + (2 * sizeof(ulong));

        var span = output.GetSpan(Most);
        var at = 0;

        span[at++] = (byte)kind;
        BinaryPrimitives.WriteUInt32LittleEndian(span[at..], typeId);
        at += sizeof(uint);

        if (expected is not { } state)
        {
            span[at++] = NoExpectation;
        }
        else if (state.IsInt64Version)
        {
            span[at++] = ExpectsInt64Version;
            BinaryPrimitives.WriteInt64LittleEndian(span[at..], state.Int64Version);
        }
        else
        {
            span[at++] = ExpectsRevision;
            BinaryPrimitives.WriteUInt64LittleEndian(span[at..], state.Revision.High);
            BinaryPrimitives.WriteUInt64LittleEndian(span[(at + sizeof(ulong))..], state.Revision.Low);
        }

        output.Advance(at + ExpectationLength(expected));
    }

    private static int ExpectationLength(ExpectedState? expected)
    {
        if (expected is not { } state)
        {
            return 0;
        }

        return state.IsInt64Version ? sizeof(long) : 2 * sizeof(ulong);
    }

    // Whether the body is that of a write batch, by its first byte.
    public static bool IsBatch(in SequenceReader<byte> body) => body.TryPeek(out var kind) && kind == BatchKind;

    // The member count must fit the actual bytes before allocating the array.
    public static int ReadBatchHead(ref SequenceReader<byte> body)
    {
        body.Advance(1);

        if (!body.TryReadLittleEndian(out int count))
        {
            throw Truncated("the count of its members");
        }

        if (count < 1 || count > body.Remaining / SmallestMember)
        {
            throw Protocol.Invalid($"A forwarded write batch announces {(uint)count} members, and the {body.Remaining} bytes that follow hold from 1 to {body.Remaining / SmallestMember}.");
        }

        return count;
    }

    // The part of a single write or of a member of a batch before its key; the reader stands at the key. A
    // kind that is no write, a batch or a status lookup among them, is not valid.
    public static ForwardedWrite ReadMemberHead(ref SequenceReader<byte> body)
    {
        if (!body.TryRead(out var kind) || (kind > (byte)WriteKindEnum.Delete && kind != (byte)WriteKindEnum.Update))
        {
            throw Protocol.Invalid("A forwarded write is empty or names a kind of write that is none.");
        }

        if (!body.TryReadLittleEndian(out int typeId))
        {
            throw Truncated("its entity type");
        }

        var expected = ReadExpectation(ref body);

        // An insert has no condition but an absent key: the write path would take one with an expectation for a
        // replace.
        if (expected is not null && (WriteKindEnum)kind == WriteKindEnum.Insert)
        {
            throw Protocol.Invalid("A forwarded insert carries an expected revision, which no insert has.");
        }

        return new ForwardedWrite((WriteKindEnum)kind, (uint)typeId, expected);
    }

    private static ExpectedState? ReadExpectation(ref SequenceReader<byte> body)
    {
        if (!body.TryRead(out var mark) || mark > ExpectsInt64Version)
        {
            throw Protocol.Invalid("A forwarded write ends before what it expects of its entity, or marks it with a value that is none.");
        }

        if (mark == NoExpectation)
        {
            return null;
        }

        if (mark == ExpectsInt64Version)
        {
            return body.TryReadLittleEndian(out long version)
                ? ExpectedState.OfInt64Version(version)
                : throw Truncated("its expected version");
        }

        if (!body.TryReadLittleEndian(out long high) || !body.TryReadLittleEndian(out long low))
        {
            throw Truncated("its expected revision");
        }

        return ExpectedState.Of(new LatticeRevision((ulong)high, (ulong)low));
    }

    // The length of the root of an insert, a replace or an upsert, after its key.
    public static void WriteRootLength(IBufferWriter<byte> output, long rootLength)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(output.GetSpan(sizeof(ulong)), (ulong)rootLength);
        output.Advance(sizeof(ulong));
    }

    // The root of an insert, a replace or an upsert, after its key: what its length announces, with the
    // reader after it. Whether the root itself is valid is the check of a received root (Load.BlockImport).
    public static ReadOnlySequence<byte> ReadRoot(ref SequenceReader<byte> body)
    {
        if (!body.TryReadLittleEndian(out long length))
        {
            throw Truncated("the length of its root");
        }

        if ((ulong)length > (ulong)body.Remaining)
        {
            throw Protocol.Invalid($"A forwarded write announces a root of {(ulong)length} bytes, and {body.Remaining} follow.");
        }

        var root = body.UnreadSequence.Slice(0, length);

        body.Advance(length);

        return root;
    }

    // A request ends after its last part: the key of a delete, the root of another write, the last member of
    // a batch.
    public static void ExpectEnd(in SequenceReader<byte> body)
    {
        if (!body.End)
        {
            throw Protocol.Invalid($"A forwarded write goes on for {body.Remaining} bytes after its end.");
        }
    }

    // The bytes of the body of the reply of a write that succeeded.
    public const int ResultLength = 1 + (2 * sizeof(ulong)) + 1;

    // The reply of a write that succeeded as the payload of its one frame: its announced length and its
    // body, ResultLength bytes, written into the span, which has room for both.
    public static void WriteReply(Span<byte> payload, in LatticeWriteResult result)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(payload, ResultLength);
        WriteResult(payload[sizeof(ulong)..], result);
    }

    public static void WriteReply(IBufferWriter<byte> output, in LatticeWriteResult result, in UpdateBitmap bitmap, bool replay)
    {
        if (replay)
        {
            output.GetSpan(1)[0] = 2;
            output.Advance(1);
            WriteId(output, result.OperationId);
        }

        WriteResult(output.GetSpan(ResultLength), result);
        output.Advance(ResultLength);
        if (bitmap.Count == 0)
        {
            return;
        }

        UpdateOperands.WriteUInt32(output, (uint)bitmap.Count);
        UpdateOperands.WriteBytes(output, bitmap.Bits!);
    }

    private static void WriteResult(Span<byte> span, in LatticeWriteResult result)
    {
        span[0] = 0;
        BinaryPrimitives.WriteUInt64LittleEndian(span[1..], result.Position.History);
        BinaryPrimitives.WriteUInt64LittleEndian(span[(1 + sizeof(ulong))..], result.Position.Sequence);
        span[ResultLength - 1] = result.Changed ? (byte)1 : (byte)0;
    }

    // The reply of a write the master refused, with the identity of the unique index it names when it is
    // UniqueConstraintViolation. The message may be as long as the master made it, longer than a span of
    // the output holds, so it is encoded into the spans as the output gives them.
    public static void WriteReply(IBufferWriter<byte> output, LatticeException refusal, int? indexId)
    {
        var head = output.GetSpan(1 + sizeof(int) + sizeof(uint));
        var message = refusal.Message.AsSpan();

        head[0] = 1;
        BinaryPrimitives.WriteInt32LittleEndian(head[1..], (int)refusal.Error);
        BinaryPrimitives.WriteUInt32LittleEndian(head[(1 + sizeof(int))..], (uint)Encoding.UTF8.GetByteCount(message));
        output.Advance(1 + sizeof(int) + sizeof(uint));

        Protocol.WriteUtf8(output, message);

        const int Most = 1 + sizeof(int) + 1 + sizeof(int) + 1 + (2 * sizeof(ulong)) + 1 + sizeof(int);

        var tail = output.GetSpan(Most);
        var at = WriteOptional(tail, refusal.Limit is { } limit ? (int)limit : null);

        at += WriteOptional(tail[at..], refusal.OperationIndex);
        at += WritePosition(tail[at..], refusal.CommittedPosition);
        at += WriteOptional(tail[at..], indexId);
        output.Advance(at);
    }

    // A status observation is self-contained. No original commands or
    // entity types remain on the caller to decode its outcomes.
    public static void WriteStatus(IBufferWriter<byte> output, LatticeOperationId id, LatticeOperationStatus status)
    {
        output.GetSpan(1)[0] = 3;
        output.Advance(1);
        WriteId(output, id);
        output.GetSpan(1)[0] = (byte)status.State;
        output.Advance(1);
        if (status.Result is { } result)
        {
            WriteResult(output.GetSpan(ResultLength), result);
            output.Advance(ResultLength);
            var changes = status.CommandChanges!;
            UpdateOperands.WriteUInt32(output, (uint)changes.Count);
            foreach (var changed in changes)
            {
                output.GetSpan(1)[0] = changed ? (byte)1 : (byte)0;
                output.Advance(1);
            }
        }
        else if (status.Error is { } error)
        {
            UpdateOperands.WriteUInt32(output, (uint)error);
            UpdateOperands.WriteUInt32(output, unchecked((uint)(status.OperationIndex ?? -1)));
            if (status.IndexName is { } name)
            {
                Protocol.WriteUtf8(output, name);
            }
        }
    }

    private static LatticeOperationStatus ReadStatus(ref SequenceReader<byte> body, LeadershipLine leaderships, LatticeOperationId id)
    {
        if (!body.TryRead(out var code) || !Enum.IsDefined((LatticeOperationStateEnum)code))
        {
            throw Protocol.Invalid("An operation status has no valid state.");
        }

        var state = (LatticeOperationStateEnum)code;
        if (state == LatticeOperationStateEnum.Committed)
        {
            if (ReadMark(ref body, "a status result"))
            {
                throw Protocol.Invalid("A commit status must carry a result.");
            }

            var position = ReadBarePosition(ref body, leaderships, "its commit position");
            var changed = ReadMark(ref body, "Changed");
            if (position.History != id.History || position.Sequence == 0
                || !body.TryReadLittleEndian(out int count) || count < 0 || count != body.Remaining)
            {
                throw Protocol.Invalid("A commit status has an invalid position or command count.");
            }

            var changes = new bool[count];
            for (var index = 0; index < count; index++)
            {
                changes[index] = ReadMark(ref body, "a command result");
                if (!changed && changes[index])
                {
                    throw Protocol.Invalid("A commit marked unchanged has a changed command.");
                }
            }

            var result = new LatticeWriteResult(position, changed).WithOperation(id);
            return new LatticeOperationStatus(state, result, commandChanges: changes);
        }

        if (state == LatticeOperationStateEnum.Rejected)
        {
            if (!body.TryReadLittleEndian(out int error) || !LatticeOperationStatus.IsTerminalRejection((LatticeErrorEnum)error)
                || !body.TryReadLittleEndian(out int index) || index < -1)
            {
                throw Protocol.Invalid("An operation rejection has an invalid error or member.");
            }

            string? name = null;
            if ((LatticeErrorEnum)error == LatticeErrorEnum.UniqueConstraintViolation)
            {
                if (body.End)
                {
                    throw Protocol.Invalid("A unique rejection has no index name.");
                }

                try
                {
                    name = Protocol.StrictUtf8.GetString(body.UnreadSequence);
                }
                catch (DecoderFallbackException)
                {
                    throw Protocol.Invalid("A rejected operation names an index with invalid text.");
                }

                body.Advance(body.Remaining);
            }

            return new LatticeOperationStatus(state, error: (LatticeErrorEnum)error, operationIndex: index < 0 ? null : index, indexName: name);
        }

        return new LatticeOperationStatus(state);
    }

    // The reply in the body (see the class). A position travels without its leadership, which the line of the child names.
    public static ForwardedReply ReadReply(ReadOnlySequence<byte> body, LeadershipLine leaderships, LatticeOperationId id, bool status, int commands,
        bool onlyUpdates)
    {
        var reader = new SequenceReader<byte>(body);
        reader.TryPeek(out var tag);
        var replay = tag == 2;
        if (replay || tag == 3)
        {
            reader.Advance(1);
            if (ReadId(ref reader) != id || status != (tag == 3))
            {
                throw Protocol.Invalid("A status or replay reply does not match the outstanding operation.");
            }

            if (status)
            {
                var observation = ReadStatus(ref reader, leaderships, id);
                ExpectEndOfReply(reader);
                return new ForwardedReply(null, null, null, Status: observation);
            }
        }
        else if (status && tag != 1)
        {
            throw Protocol.Invalid("A status lookup received a write result.");
        }

        if (!ReadMark(ref reader, "a reply"))
        {
            var position = ReadBarePosition(ref reader, leaderships, "its position");

            if (!reader.TryRead(out var changed) || changed > 1)
            {
                throw Protocol.Invalid("The reply of a forwarded write ends before Changed, or Changed is neither 0 nor 1.");
            }

            var bits = commands == 0 ? null : ReadOutcomes(ref reader, commands, changed != 0, onlyUpdates);
            ExpectEndOfReply(reader);

            return new ForwardedReply(new LatticeWriteResult(position, changed == 1).WithOperation(id), null, null, bits, replay);
        }

        if (replay)
        {
            throw Protocol.Invalid("A replay result cannot be a refusal.");
        }

        if (!reader.TryReadLittleEndian(out int error) || !Enum.IsDefined((LatticeErrorEnum)error))
        {
            throw Protocol.Invalid("The refusal of a forwarded write ends before its error, or names an error that is none.");
        }

        if (!reader.TryReadLittleEndian(out int length) || (uint)length > (ulong)reader.Remaining)
        {
            throw Protocol.Invalid("The refusal of a forwarded write does not hold the message it announces.");
        }

        string message;

        try
        {
            message = Protocol.StrictUtf8.GetString(reader.UnreadSequence.Slice(0, length));
        }
        catch (DecoderFallbackException exception)
        {
            throw Protocol.Invalid($"The message of the refusal of a forwarded write is not well-formed UTF-8 ({exception.Message}).");
        }

        reader.Advance(length);

        LatticeLimitEnum? limit = null;

        if (ReadMark(ref reader, "its limit"))
        {
            if (!reader.TryReadLittleEndian(out int value) || !Enum.IsDefined((LatticeLimitEnum)value))
            {
                throw Protocol.Invalid("The refusal of a forwarded write ends in its limit, or names a limit that is none.");
            }

            limit = (LatticeLimitEnum)value;
        }

        int? operationIndex = null;

        if (ReadMark(ref reader, "its operation index"))
        {
            if (!reader.TryReadLittleEndian(out int index))
            {
                throw Truncated("its operation index");
            }

            operationIndex = index;
        }

        var committed = ReadPosition(ref reader, leaderships, "its committed position");
        int? indexId = null;

        if (ReadMark(ref reader, "its unique index"))
        {
            if (!reader.TryReadLittleEndian(out int uniqueId))
            {
                throw Truncated("its unique index");
            }

            indexId = uniqueId;
        }

        if ((indexId is not null) != ((LatticeErrorEnum)error == LatticeErrorEnum.UniqueConstraintViolation))
        {
            throw Protocol.Invalid($"The refusal of a forwarded write is {(LatticeErrorEnum)error} and {(indexId is null ? "names no" : "names a")} unique index; UniqueConstraintViolation names one and no other refusal does.");
        }

        ExpectEndOfReply(reader);

        return new ForwardedReply(null, new LatticeException((LatticeErrorEnum)error, message)
        {
            OperationId = id,
            Limit = limit,
            OperationIndex = operationIndex,
            CommittedPosition = committed,
        }, indexId);
    }

    private static byte[] ReadOutcomes(ref SequenceReader<byte> reader, int commands, bool changed, bool onlyUpdates)
    {
        var expected = UpdateOutcome.BitmapLength(commands);
        if (UpdateOperands.ReadUInt32(ref reader) != (uint)commands || reader.Remaining != expected)
        {
            throw Protocol.Invalid("The command count or bitmap length differs from the forwarded request.");
        }

        var body = reader.UnreadSequence;
        var paddingStarts = commands % 8;
        if (paddingStarts != 0)
        {
            var last = new SequenceReader<byte>(body.Slice(expected - 1));
            if (!last.TryRead(out var padding) || (padding >> paddingStarts) != 0)
            {
                throw Protocol.Invalid("The forwarded reply has nonzero command bitmap padding.");
            }
        }

        var bits = body.ToArray();
        var hasChange = Array.Exists(bits, static value => value != 0);
        if ((hasChange && !changed) || (onlyUpdates && hasChange != changed))
        {
            throw Protocol.Invalid("The forwarded reply's Changed disagrees with its command bitmap.");
        }

        reader.Advance(expected);
        return bits;
    }

    // The name of the unique index a refusal identifies. An undeclared
    // identity is invalid even if the request has already timed out.
    public static string NameIndex(int id, LatticeEntityType entityType)
    {
        foreach (var index in entityType.Indexes)
        {
            if (index.Id == id && index.IsUnique)
            {
                return index.Name;
            }
        }

        throw Protocol.Invalid($"The master refused a forwarded write of {entityType.Name} for the unique index {id}, which {entityType.Name} does not declare.");
    }

    private static LatticeException Truncated(string part) => Protocol.Invalid($"A forwarded write or its reply ends before {part}.");

    private static void ExpectEndOfReply(in SequenceReader<byte> reader)
    {
        if (!reader.End)
        {
            throw Protocol.Invalid($"The reply of a forwarded write goes on for {reader.Remaining} bytes after its end.");
        }
    }

    // A mark of presence: true for 1, false for 0, ValidationFailed for anything else or none.
    private static bool ReadMark(ref SequenceReader<byte> reader, string part)
    {
        if (!reader.TryRead(out var mark) || mark > 1)
        {
            throw Protocol.Invalid($"A forwarded write or its reply ends before {part}, or marks it with a value that is neither 0 nor 1.");
        }

        return mark == 1;
    }

    // An optional Int32: its mark and the value; the bytes written.
    private static int WriteOptional(Span<byte> span, int? value)
    {
        if (value is not { } present)
        {
            span[0] = 0;

            return 1;
        }

        span[0] = 1;
        BinaryPrimitives.WriteInt32LittleEndian(span[1..], present);

        return 1 + sizeof(int);
    }

    // An optional position: its mark, its history and its sequence; the bytes written.
    private static int WritePosition(Span<byte> span, LatticePosition? position)
    {
        if (position is not { } present)
        {
            span[0] = 0;

            return 1;
        }

        span[0] = 1;
        BinaryPrimitives.WriteUInt64LittleEndian(span[1..], present.History);
        BinaryPrimitives.WriteUInt64LittleEndian(span[(1 + sizeof(ulong))..], present.Sequence);

        return 1 + (2 * sizeof(ulong));
    }

    // An optional position: its mark, then the position.
    private static LatticePosition? ReadPosition(ref SequenceReader<byte> reader, LeadershipLine leaderships, string part) =>
        ReadMark(ref reader, part) ? ReadBarePosition(ref reader, leaderships, part) : null;

    // A position without its mark; one whose history is 0 is no position.
    private static LatticePosition ReadBarePosition(ref SequenceReader<byte> reader, LeadershipLine leaderships, string part)
    {
        if (!reader.TryReadLittleEndian(out long history) || !reader.TryReadLittleEndian(out long sequence))
        {
            throw Truncated(part);
        }

        if (history == 0)
        {
            throw Protocol.Invalid($"A forwarded write or its reply gives {part} with the history 0, which is no position.");
        }

        return leaderships.PositionOf((ulong)history, (ulong)sequence);
    }
}
