namespace Moltaro.Lattice.Access.Updates;

// The point where the core hands a single update to the set that executes it, under the ID of the write it
// repeats, or a new one for the default value.
internal interface IUpdateExecutor
{
    ValueTask<LatticeWriteResult> ExecuteUpdateAsync(object key, UpdateInput update, LatticeRevision? expectedRevision,
        LatticeOperationId repeatOf, CancellationToken cancellationToken);
}
