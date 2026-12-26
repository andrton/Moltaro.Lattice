namespace Moltaro.Lattice.Engine.Tests.Replication.Handshakes;

// Where a Hello and a HelloReply carry the name of their database (docs/design/milestone-1-engine-contract.md,
// "Replication transport and initial loading"): the field of the name (DatabaseNames.Field) follows the 108
// bytes of the fields before it and ends the payload, which a MemoryOnly master follows with no leadership.
internal static class HelloName
{
    public const int Offset = 108;

    // The field of the payload of the frame, read apart from the codec.
    public static byte[] Of(WireFrame frame) => frame.Payload[Offset..];

    // The frame with the field given in the place of its own, its body length and check made for it.
    public static WireFrame With(WireFrame frame, byte[] field)
    {
        Assert.Equal(DatabaseNames.FieldSize, field.Length);

        return frame.WithPayload([.. frame.Payload[..Offset], .. field]);
    }
}
