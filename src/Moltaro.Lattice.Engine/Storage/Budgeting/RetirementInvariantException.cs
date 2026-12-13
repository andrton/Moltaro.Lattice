namespace Moltaro.Lattice.Storage.Budgeting;

// A visible replacement has no reserved retirement slot. Storage can no
// longer prove coherence, even if a later attempt could make room.
internal sealed class RetirementInvariantException()
    : InvalidOperationException("The retirement queue has no room for a reserved item.");
