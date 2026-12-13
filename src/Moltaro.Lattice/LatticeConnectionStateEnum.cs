namespace Moltaro.Lattice;

/// <summary>The local view of a child's connection to its master.</summary>
public enum LatticeConnectionStateEnum
{
    /// <summary>A master has no upstream connection.</summary>
    NotApplicable = 0,

    /// <summary>The child has yet to open or has closed.</summary>
    Inactive = 1,

    /// <summary>The child is establishing the connection.</summary>
    Connecting = 2,

    /// <summary>
    /// The child is loading, catching up or following. A live link alone cannot
    /// establish whether the master is responsive or the child is up to date.
    /// </summary>
    Connected = 3,

    /// <summary>The child has confirmed loss of its master or has faulted locally.</summary>
    Disconnected = 4,
}
