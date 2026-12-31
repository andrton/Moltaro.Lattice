namespace Moltaro.Lattice.Engine.Tests.Replication.Connections;

// The operations of a FrameConnection that wait on its socket with a token.
public enum ConnectionOperationEnum
{
    ReceiveAhead,
    WaitForPeer,
    Receive,
    ReceiveWithReading,
    Send,
    SendPart,
}
