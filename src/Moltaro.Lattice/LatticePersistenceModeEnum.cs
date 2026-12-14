namespace Moltaro.Lattice;

/// <summary>
/// Persistence mode of a database instance. It is selected when the instance is created
/// and stays fixed for the instance lifetime.
/// </summary>
public enum LatticePersistenceModeEnum
{
    /// <summary>
    /// The master persists its catalog, journal and operation receipts through the
    /// configured provider. A write succeeds after durable commit and local publication.
    /// A failed storage transition faults the master. Reopen to recover the committed
    /// history and check uncertain writes by their original operation IDs.
    /// </summary>
    Durable = 0,

    /// <summary>
    /// The engine persists nothing: no data, schema, journal or shutdown dump. A write
    /// succeeds after atomic local publication and does not survive the loss of the instance.
    /// </summary>
    MemoryOnly = 1,
}
