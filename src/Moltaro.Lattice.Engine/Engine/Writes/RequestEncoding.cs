using System.Buffers;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Access.Values;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Replication.Updates;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Writes;

// A direct write hashes the same bytes a child sends after the ID and
// dependency. The master hashes a forwarded body itself, before preparation
// can replace a supplied spelling with the one already stored.
internal static class RequestEncoding
{
    public static byte[] Fingerprint(LatticeFingerprint schema, EntityTable table, WriteKindEnum kind, in EntityKey key,
        object?[]? values, UpdateInput? update, LatticeRevision? expectedRevision, byte[]? keyWidths)
    {
        using var hash = new RequestHash(schema);
        Write(hash, table, kind, key, values, update, expectedRevision, keyWidths);
        return hash.Finish();
    }

    public static byte[] Fingerprint(LatticeFingerprint schema, BatchMember[] members)
    {
        using var hash = new RequestHash(schema);
        Write(hash, members);
        return hash.Finish();
    }

    public static byte[] Fingerprint(LatticeFingerprint schema, ReadOnlySequence<byte> body)
    {
        using var hash = new RequestHash(schema);
        foreach (var piece in body)
        {
            hash.Write(piece.Span);
        }

        return hash.Finish();
    }

    public static void Write(IBufferWriter<byte> output, EntityTable table, WriteKindEnum kind, in EntityKey key,
        object?[]? values, UpdateInput? update, LatticeRevision? expectedRevision, byte[]? keyWidths)
    {
        var widths = values is null ? keyWidths : ReferenceWidths.OfRoot(table.EntityType, values);
        if (!WriteMember(output, table, kind, key, update, expectedRevision, widths, sized: true))
        {
            return;
        }

        var writer = new RootWriter(table.Layout, ExportedValues.OfRoot(table.Layout, values!));
        try
        {
            RootValues.Write(ref writer, table.EntityType, values!);
            SizeRest(output, sizeof(ulong) + RootEnvelope.Size + writer.ExportLength);
            WriteEnvelope(output, table, writer.ExportLength);
            writer.Export(output);
        }
        catch
        {
            writer.Abandon();
            throw;
        }
    }

    public static void Write(IBufferWriter<byte> output, BatchMember[] members)
    {
        if (output is OutgoingMessage message)
        {
            Size(message, members);
        }

        ForwardEncoding.WriteBatchHead(output, members.Length);
        foreach (ref readonly var member in members.AsSpan())
        {
            if (!WriteMember(output, member.Table, member.Kind, member.Key, member.Update, member.ExpectedRevision, member.InputWidths, sized: false))
            {
                continue;
            }

            WriteEnvelope(output, member.Table, member.Root.Length);
            if (output is OutgoingMessage request)
            {
                // The root the builder exported, which its charge holds until the request is released (Forwarder).
                request.Refer(member.Root);
                continue;
            }

            foreach (var piece in member.Root)
            {
                UpdateOperands.WriteBytes(output, piece.Span);
            }
        }
    }

    // A batch's request is sized before its members are written: for each, the bytes WriteMember writes and the envelope
    // of its root, and the references to the roots.
    private static void Size(OutgoingMessage request, BatchMember[] members)
    {
        var held = (long)ForwardEncoding.BatchHeadLength;
        var roots = 0;
        foreach (ref readonly var member in members.AsSpan())
        {
            held += MemberLength(member);
            if (member.Update is null && member.Kind != WriteKindEnum.Delete)
            {
                held += sizeof(ulong) + RootEnvelope.Size;
                roots++;
            }
        }

        request.SizeReferences(roots);
        request.SizeRest(held);
    }

    // The bytes WriteMember writes for the member.
    private static long MemberLength(in BatchMember member)
    {
        var length = (long)ForwardEncoding.MemberHeadLength(member.ExpectedRevision);
        if (member.Kind is WriteKindEnum.Update or WriteKindEnum.Delete && member.InputWidths is { } inputWidths)
        {
            length += inputWidths.Length - inputWidths.AsSpan().Count((byte)0);
        }

        length += member.Table.Keys.KeyLength(member.Key);
        if (member.Kind != WriteKindEnum.Delete && member.Table.EntityType.HoldsCompositeReferences)
        {
            var widths = member.Update is null ? member.InputWidths : OperandWidths(member.Update.Commands);
            length += sizeof(uint) + (widths?.Length ?? 0);
        }

        if (member.Update is { } update)
        {
            length += sizeof(ulong) + UpdateCommands.Length(member.Table.Layout.Structure, update.Commands);
        }

        return length;
    }

    private static void WriteEnvelope(IBufferWriter<byte> output, EntityTable table, long length)
    {
        ForwardEncoding.WriteRootLength(output, RootEnvelope.Size + length);
        RootEnvelope.Write(output, (uint)table.EntityType.Id, lastMutation: 0, member: 0);
    }

    // True when a full root follows the key. Delete and update keys record
    // the supplied integer type at each integer field in schema order.
    // A sized member is a single write, whose request knows its rest once its key, its commands or its root are known.
    private static bool WriteMember(IBufferWriter<byte> output, EntityTable table, WriteKindEnum kind, in EntityKey key,
        UpdateInput? update, LatticeRevision? revision, byte[]? inputWidths, bool sized)
    {
        ForwardEncoding.WriteMemberHead(output, kind, (uint)table.EntityType.Id, revision);
        if (kind is WriteKindEnum.Update or WriteKindEnum.Delete && inputWidths is not null)
        {
            foreach (var width in inputWidths)
            {
                if (width != 0)
                {
                    output.GetSpan(1)[0] = width;
                    output.Advance(1);
                }
            }
        }

        if (sized && kind == WriteKindEnum.Delete)
        {
            SizeRest(output, table.Keys.KeyLength(key));
        }

        table.Keys.WriteKey(key, output);
        if (kind != WriteKindEnum.Delete && table.EntityType.HoldsCompositeReferences)
        {
            var widths = update is null ? inputWidths : OperandWidths(update.Commands);
            UpdateOperands.WriteUInt32(output, (uint)(widths?.Length ?? 0));
            UpdateOperands.WriteBytes(output, widths);
        }

        if (update is null)
        {
            return kind != WriteKindEnum.Delete;
        }

        var layout = table.Layout.Structure;
        var length = UpdateCommands.Length(layout, update.Commands);
        if (sized)
        {
            SizeRest(output, sizeof(ulong) + length);
        }

        ForwardEncoding.WriteRootLength(output, length);
        UpdateCommands.Write(output, layout, update.Commands);
        return false;
    }

    // A request sizes its pieces for the bytes it still writes (OutgoingMessage.SizeRest); a hash takes them as they come.
    private static void SizeRest(IBufferWriter<byte> output, long bytes)
    {
        if (output is OutgoingMessage request)
        {
            request.SizeRest(bytes);
        }
    }

    private static byte[]? OperandWidths(ReadOnlySpan<UpdateCommand> commands)
    {
        var widths = new ReferenceWidths();
        foreach (ref readonly var command in commands)
        {
            if (UpdateCommand.FirstOf(command.Kind, command.Declaration) is { } first)
            {
                widths.Add(first, command.First);
            }

            if (command.Kind == UpdateCommandKindEnum.MapSet)
            {
                widths.Add(command.Declaration.Value!, command.Second);
            }
        }

        return widths.ToArray();
    }

    public static EntityKey ReadKey(EntityTable table, WriteKindEnum kind, ref SequenceReader<byte> body)
    {
        if (kind is WriteKindEnum.Delete or WriteKindEnum.Update)
        {
            foreach (var field in table.EntityType.PrimaryKey)
            {
                if (FieldTypes.IsInteger(field.Declaration.Type))
                {
                    ReadWidth(ref body);
                }
            }
        }

        var key = table.Keys.ReadKey(ref body);
        if (kind != WriteKindEnum.Delete && table.EntityType.HoldsCompositeReferences)
        {
            // The master already hashed these bytes. Only the normalized
            // values ever enter storage or the replication stream.
            var count = UpdateOperands.ReadUInt32(ref body);
            for (var index = 0U; index < count; index++)
            {
                ReadWidth(ref body);
            }
        }

        return key;
    }

    private static void ReadWidth(ref SequenceReader<byte> body)
    {
        if (!body.TryRead(out var width) || !FieldTypes.IsInteger((LatticeFieldTypeEnum)width))
        {
            throw Protocol.Invalid("A request is missing a valid supplied integer type for its key or reference.");
        }
    }
}
