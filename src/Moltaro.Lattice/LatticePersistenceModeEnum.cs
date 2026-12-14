namespace Moltaro.Lattice;

/// <summary>
/// Persistence mode of a database instance. It is selected when the instance is created
/// and stays fixed for the instance lifetime.
/// </summary>
public enum LatticePersistenceModeEnum
{
    /// <summary>
    /// A master saves its identity, history and schema through its persistence provider
    /// and recovers that catalog on reopen. Only the catalog is supported today.
    /// A write requires durable acknowledgment and local publication to succeed, so the
    /// master currently refuses every write before admission.
    /// </summary>
    Durable = 0,

    /// <summary>
    /// The engine persists nothing: no data, schema, journal or shutdown dump. A write
    /// succeeds after atomic local publication and does not survive the loss of the instance.
    /// </summary>
    MemoryOnly = 1,
}
