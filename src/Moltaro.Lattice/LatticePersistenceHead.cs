namespace Moltaro.Lattice;

/// <summary>Committed counters and admission state at acquisition. A new store starts with zeros and empty state.</summary>
/// <param name="Sequence">Last committed journal position.</param>
/// <param name="LastRootId">Highest stored root ID ever allocated, including deleted roots.</param>
/// <param name="AdmissionState">Engine metadata for admission generations, retention and the UTC clock floor.</param>
/// <param name="BaseSequence">
/// The position of the saved base: the base and the journal after this position recover
/// the store. Zero until the engine first moves it, even when roots are already saved.
/// </param>
/// <param name="BaseState">Engine metadata saved with that position. Empty until the first move.</param>
public readonly record struct LatticePersistenceHead(
    ulong Sequence, long LastRootId, ReadOnlyMemory<byte> AdmissionState,
    ulong BaseSequence = 0, ReadOnlyMemory<byte> BaseState = default);
