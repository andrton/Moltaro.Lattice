using System.Buffers;

namespace Moltaro.Lattice.PostgreSql;

internal sealed partial class PostgreSqlSession
{
    public IAsyncEnumerable<ReadOnlySequence<byte>> ReadBaseAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException("The PostgreSQL provider does not save a base yet.");

    public ValueTask SaveBaseAsync(ReadOnlyMemory<long> removedRootIds, ReadOnlyMemory<LatticeSavedRoot> roots,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("The PostgreSQL provider does not save a base yet.");

    public ValueTask MoveBaseAsync(ulong sequence, ReadOnlyMemory<byte> state, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The PostgreSQL provider does not save a base yet.");
}
