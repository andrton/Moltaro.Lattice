namespace Moltaro.Lattice.Measurements.Workload;

// What a step of the churn trace does to one root.
internal enum ChurnStepKindEnum
{
    // Writes the record given in place of the entity of its key, which exists.
    Replace,

    // Deletes the entity of the key given, which exists.
    Delete,

    // Inserts the record given, whose key no entity has.
    Insert,
}
