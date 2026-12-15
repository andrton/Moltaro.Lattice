namespace Moltaro.Lattice.Replication.Forwarding;

// What one frame did to the message it belongs to (MessageAssembler).
internal enum MessageStepEnum
{
    // The message needs more frames.
    Partial = 1,

    // The frame completed the message, whose body is whole.
    Whole = 2,

    // The announced length did not fit, or the master gave the request up at a piece it could not hold. The
    // master drops the request and its remaining frames. The child keeps its reply prefix and retries this frame.
    Refused = 3,

    // The frame was the last of a request refused at an earlier frame.
    Dropped = 4,

    // The budget could not hold the piece of a request frame: nothing of the frame was taken, and the master
    // takes it again once the piece is reserved, or gives the request up.
    NeedsMemory = 5,
}
