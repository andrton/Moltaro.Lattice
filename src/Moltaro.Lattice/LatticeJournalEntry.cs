using System.Buffers;

namespace Moltaro.Lattice;

/// <summary>A complete committed write to replay, including every member of a batch.</summary>
/// <param name="Sequence">Position assigned by the provider at commit.</param>
/// <param name="OperationId">Operation that produced this entry.</param>
/// <param name="Effects">Possibly segmented bytes valid until the next move or disposal of the enumerator.</param>
public readonly record struct LatticeJournalEntry(
    ulong Sequence, LatticeOperationId OperationId, ReadOnlySequence<byte> Effects);
