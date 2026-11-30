namespace Moltaro.Lattice.Replication.Transactions;

// What one effect of a committed transaction does to one entity. Its value is the first byte of the
// effect (TransactionFormat). No kind has the value zero.
internal enum EffectKindEnum : byte
{
    // The entity has the state of the root the effect carries: an insert, a replace, an upsert.
    Write = 1,

    // The entity of the key the effect carries is deleted.
    Delete = 2,

    // A write that changed nothing, a delete of an absent key: only its position, so that a child's
    // position follows its master's.
    Unchanged = 3,

    // Effective commands applied to one published predecessor.
    Update = 4,
}
