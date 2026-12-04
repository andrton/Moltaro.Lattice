namespace Moltaro.Lattice.Measurements.Workload;

// What one logical root change of the write trace or of the churn trace does.
internal enum RootChangeKindEnum
{
    // A partial update that assigns one field of the entity of the key, which exists.
    Assign,

    // Writes the whole record in place of the entity of its key, which exists.
    Save,

    // Inserts the record, whose key no entity has.
    Insert,

    // Deletes the entity of the key, which exists.
    Delete,
}
