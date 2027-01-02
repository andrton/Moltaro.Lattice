namespace Moltaro.Lattice.Replication;

// What a frame of the replication transport carries. No kind has the value
// zero, so a header of zeros names none.
internal enum FrameKindEnum : ushort
{
    // From a child to its master: who it is and what it holds (HelloBody).
    Hello = 1,

    // From a master to a child it accepted: the master's own HelloBody.
    HelloReply = 2,

    // A part of the schema of the master and of the counts of its roots (Load.SchemaTransfer).
    Schema = 3,

    // Roots of the database, or a part of one (Load.RootFramer).
    Blocks = 4,

    // The end of the load: where it ended and how many roots it sent (Load.LoadEndBody).
    LoadEnd = 5,

    // From a master to a peer it does not accept: the reason (RefuseReasonEnum). The master closes the
    // connection after it.
    Refuse = 6,

    // From a master to a child after LoadEnd: a committed transaction, or a part of one
    // (Transactions.TransactionFormat). 8 is not used: a transaction ends where its announced length
    // ends, so no frame has to mark it.
    Transaction = 7,

    // From a child to its master: the sequence up to which the child has applied all it has received
    // (Transactions.TransactionFormat).
    Applied = 9,

    // From a child to its master: a write the child forwards, or a part of one (Forwarding.ForwardEncoding).
    WriteRequest = 10,

    // From a master to a child: the answer to a forwarded write, or a part of one (Forwarding.ForwardEncoding).
    WriteReply = 11,

    // From a master that closes in order or is faulted to a child, once, after the replies and the tail it
    // sends the child and before the end of its sending side: every request of the connection not answered
    // before it was not executed and will not be. It has no payload, and its correlation id is 0.
    Closed = 12,

    // From either node once it has sent nothing for the interval its peer asked for, between complete messages. It
    // confirms nothing, and no acknowledgement is due.
    Heartbeat = 13,

    // A new admission generation for fresh writes, between complete messages.
    Generation = 14,

    // From a master to a child that waits for a turn to load, only before HelloReply: a turn freed for
    // another child (Engine.Children.LoadTurns). It counts as progress of the child's open. It has no
    // payload and no flags, and its correlation id is 0.
    Waiting = 15,

    // One lock message per frame, with its own acquisition ID in the payload.
    LockRequest = 16,
    LockReply = 17,
}
