namespace Moltaro.Lattice.Replication.Forwarding;

// What one frame did to the message it belongs to (MessageAssembler).
internal enum MessageStepEnum
{
    // The message needs more frames.
    Partial = 1,

    // The frame completed the message, whose body is whole.
    Whole = 2,

    // The announced length or the next piece did not fit. The master drops the request and its
    // remaining frames. The child keeps its reply prefix and retries this frame.
    Refused = 3,

    // The frame was the last of a request refused at an earlier frame.
    Dropped = 4,
}
