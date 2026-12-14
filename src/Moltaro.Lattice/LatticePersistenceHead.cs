namespace Moltaro.Lattice;

/// <summary>Committed counters and admission state at acquisition. A new store starts with zeros and empty state.</summary>
/// <param name="Sequence">Last committed journal position.</param>
/// <param name="LastRootId">Highest stored root ID ever allocated, including deleted roots.</param>
/// <param name="AdmissionState">Engine metadata for admission generations, retention and the UTC clock floor.</param>
public readonly record struct LatticePersistenceHead(
    ulong Sequence, long LastRootId, ReadOnlyMemory<byte> AdmissionState);
