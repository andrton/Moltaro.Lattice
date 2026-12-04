namespace Moltaro.Lattice.Measurements.Workload;

// One call of the write trace and the logical root changes it makes: one for a single-root call, two
// for the batch.
internal sealed record WriteCall(WriteCallKindEnum Kind, IReadOnlyList<WriteChange> Changes);
