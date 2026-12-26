namespace Moltaro.Lattice.Replication;

// Why a master refuses a peer in the handshake: the difference HelloCheck finds, or a position it cannot go on from
// (Engine.Children.Capture.Resume).
internal enum RefuseReasonEnum : ushort
{
    // The peer holds another database.
    Database = 1,

    // The peer holds another history of the database.
    History = 2,

    // The peer holds another schema.
    Schema = 3,

    // The peer speaks another wire format, stores roots in another layout or byte order, or compares
    // text by another version of the case table.
    Format = 4,

    // The peer is not a child.
    Role = 5,

    // The child holds a state this master never had, or the master no longer holds the changes after it.
    Position = 6,
}
