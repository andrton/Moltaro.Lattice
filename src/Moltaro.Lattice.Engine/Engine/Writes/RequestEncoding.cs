using System.Buffers;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Updates;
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
        if (!WriteMember(output, table, kind, key, update, expectedRevision, keyWidths))
        {
            return;
        }

        var writer = new RootWriter(table.Layout, ExportedValues.OfRoot(table.Layout));
        try
        {
            RootValues.Write(ref writer, table.EntityType, values!);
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
        ForwardEncoding.WriteBatchHead(output, members.Length);
        foreach (ref readonly var member in members.AsSpan())
        {
            if (WriteMember(output, member.Table, member.Kind, member.Key, member.Update, member.ExpectedRevision, member.KeyWidths))
            {
                WriteEnvelope(output, member.Table, member.Root.Length);
                foreach (var piece in member.Root)
                {
                    UpdateOperands.WriteBytes(output, piece.Span);
                }
            }
        }
    }

    private static void WriteEnvelope(IBufferWriter<byte> output, EntityTable table, long length)
    {
        ForwardEncoding.WriteRootLength(output, RootEnvelope.Size + length);
        RootEnvelope.Write(output, (uint)table.EntityType.Id, lastMutation: 0, member: 0);
    }

    // True when a full root follows the key. Delete and update keys record
    // the supplied integer type at each integer field in schema order.
    private static bool WriteMember(IBufferWriter<byte> output, EntityTable table, WriteKindEnum kind, in EntityKey key,
        UpdateInput? update, LatticeRevision? revision, byte[]? keyWidths)
    {
        ForwardEncoding.WriteMemberHead(output, kind, (uint)table.EntityType.Id, revision);
        if (keyWidths is not null)
        {
            foreach (var width in keyWidths)
            {
                if (width != 0)
                {
                    output.GetSpan(1)[0] = width;
                    output.Advance(1);
                }
            }
        }

        table.Keys.WriteKey(key, output);
        if (update is null)
        {
            return kind != WriteKindEnum.Delete;
        }

        var layout = table.Layout.Structure;
        ForwardEncoding.WriteRootLength(output, UpdateCommands.Length(layout, update.Commands));
        UpdateCommands.Write(output, layout, update.Commands);
        return false;
    }

    public static EntityKey ReadKey(EntityTable table, WriteKindEnum kind, ref SequenceReader<byte> body)
    {
        if (kind is WriteKindEnum.Delete or WriteKindEnum.Update)
        {
            foreach (var field in table.EntityType.PrimaryKey)
            {
                if (FieldTypes.IsInteger(field.Declaration.Type)
                    && (!body.TryRead(out var width) || !FieldTypes.IsInteger((LatticeFieldTypeEnum)width)))
                {
                    throw Protocol.Invalid("A request is missing a valid supplied integer type for its key.");
                }
            }
        }

        return table.Keys.ReadKey(ref body);
    }
}
