namespace Moltaro.Lattice;

/// <summary>
/// Committed counters, admission state and leaderships at acquisition. A new store starts with
/// zeros, empty state and the one leadership of its first open.
/// </summary>
/// <param name="Sequence">Last committed journal position.</param>
/// <param name="LastRootId">Highest stored root ID ever allocated, including deleted roots.</param>
/// <param name="AdmissionState">Engine metadata for admission generations, retention and the UTC clock floor.</param>
/// <param name="Leaderships">
/// The leaderships that wrote something, oldest first, and last the one this open took, which
/// starts at <paramref name="Sequence"/>: at most the last 1,000 together, each above the one
/// before it in both members. The last entry replaces an earlier one with the same start, whose
/// leadership wrote nothing. A new store has one entry, with the start 0. The engine refuses the
/// open with <see cref="LatticeErrorEnum.Unavailable"/> when the entries break this rule.
/// </param>
/// <param name="BaseSequence">
/// The position of the saved base: the base and the journal after this position recover
/// the store. Zero until the engine first moves it, even when roots are already saved.
/// </param>
/// <param name="BaseState">Engine metadata saved with that position. Empty until the first move.</param>
public readonly record struct LatticePersistenceHead(
    ulong Sequence, long LastRootId, ReadOnlyMemory<byte> AdmissionState,
    ReadOnlyMemory<LatticePersistenceLeadership> Leaderships,
    ulong BaseSequence = 0, ReadOnlyMemory<byte> BaseState = default);
