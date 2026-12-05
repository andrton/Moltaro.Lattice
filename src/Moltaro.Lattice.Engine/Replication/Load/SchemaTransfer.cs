using System.Buffers;
using System.Buffers.Binary;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Replication.Load;

// The first part of a load: the schema of the master and the number of roots of each of its entity
// types. The bytes are the compiled schema as LatticeSchema.Save writes it, with its own digest, and then
// one UInt64 for each entity type, in the order of LatticeSchema.EntityTypes, little-endian: the count a
// child sizes the primary index of the type from; LoadEnd still verifies the roots it received. They are
// cut into Schema frames by the rule of a root: every frame full but the last, which carries
// Protocol.EndsABody.
internal static class SchemaTransfer
{
    // The schema in its compiled form, once for every child of a master.
    public static byte[] Saved(LatticeSchema schema)
    {
        using var stream = new MemoryStream();

        schema.Save(stream);

        return stream.ToArray();
    }

    // Adds the Schema frames of the saved schema and of the counts to the connection, and sends what waits
    // before a frame that would not fit beside it (FrameConnection.Fits). What stays waiting goes with the
    // next send.
    public static async ValueTask AddAsync(FrameConnection connection, byte[] savedSchema, long[] counts, CancellationToken cancellationToken)
    {
        var bytes = new byte[savedSchema.Length + (counts.Length * sizeof(ulong))];

        savedSchema.CopyTo(bytes, 0);

        for (var index = 0; index < counts.Length; index++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(savedSchema.Length + (index * sizeof(ulong))), (ulong)counts[index]);
        }

        var added = 0;

        do
        {
            var part = Math.Min(bytes.Length - added, Protocol.MaxDataPayload);

            if (!connection.Fits(part))
            {
                await connection.SendAsync(cancellationToken).ConfigureAwait(false);
            }

            connection.Add(FrameKindEnum.Schema, added + part == bytes.Length ? Protocol.EndsABody : 0, bytes.AsSpan(added, part));
            added += part;
        }
        while (added < bytes.Length);
    }

    // Reads what the Schema frames of a load carried: the schema, and the count of roots of each of its
    // entity types, in their order. ValidationFailed when the counts are not one UInt64 for each entity
    // type after the schema, or one of them is beyond what a count can be; InvalidSchema from
    // LatticeSchema.Load when the schema is not one.
    public static (LatticeSchema Schema, long[] Counts) Read(ReadOnlySequence<byte> bytes)
    {
        using var stream = new MemoryStream(bytes.ToArray(), writable: false);
        var schema = LatticeSchema.Load(stream);
        var rest = stream.Length - stream.Position;
        var types = schema.EntityTypes.Count;

        if (rest != (long)types * sizeof(ulong))
        {
            throw Protocol.Invalid($"The schema of the master is followed by {rest} bytes, not by a count for each of its {types} entity types.");
        }

        var counts = new long[types];
        Span<byte> count = stackalloc byte[sizeof(ulong)];

        for (var index = 0; index < types; index++)
        {
            stream.ReadExactly(count);

            var value = BinaryPrimitives.ReadUInt64LittleEndian(count);

            if (value > int.MaxValue)
            {
                throw Protocol.Invalid($"The master announces {value} roots of {schema.EntityTypes[index].Name}, more than a database holds.");
            }

            counts[index] = (long)value;
        }

        return (schema, counts);
    }
}
