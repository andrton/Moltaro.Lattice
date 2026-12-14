using System.Buffers;

namespace Moltaro.Lattice;

/// <summary>The engine's terminal decision for one operation of a commit group.</summary>
/// <param name="Admission">The operation's request binding and retry window, recorded in its receipt.</param>
/// <param name="Outcome">Encoded result or refusal, independent of the assigned sequence.</param>
/// <param name="Effects">
/// One complete journal entry for a success, even for a no-op or a whole batch.
/// Null records a semantic refusal without a journal position.
/// </param>
public readonly record struct LatticePersistenceDecision(
    LatticePersistenceAdmission Admission, ReadOnlyMemory<byte> Outcome,
    ReadOnlySequence<byte>? Effects);
