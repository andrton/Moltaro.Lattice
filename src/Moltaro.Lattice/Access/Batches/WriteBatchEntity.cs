using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Access.Batches;

// The entity an operation of a write batch addresses: its entity type and its primary key, which the
// batch has brought to the declared widths before adding it. Composite keys compare by the
// same ordered fields and individual text comparisons as a Map or Set holding references.
internal readonly struct WriteBatchEntity : IEquatable<WriteBatchEntity>
{
    private readonly LatticeEntityType _entityType;

    private readonly object _key;

    public WriteBatchEntity(LatticeEntityType entityType, object key)
    {
        _entityType = entityType;
        _key = key;
    }

    public bool Equals(WriteBatchEntity other)
    {
        if (!ReferenceEquals(_entityType, other._entityType))
        {
            return false;
        }

        if (_key is PrimaryKey composite)
        {
            return _entityType.Target.Equals(composite, (PrimaryKey)other._key);
        }

        return _entityType.PrimaryKey[0].Declaration.TextComparison is { } text
            ? text.Equals((string)_key, (string)other._key)
            : _key.Equals(other._key);
    }

    public override bool Equals(object? obj) => obj is WriteBatchEntity other && Equals(other);

    public override int GetHashCode()
    {
        var hash = _key switch
        {
            PrimaryKey composite => _entityType.Target.GetHashCode(composite),
            string text => _entityType.PrimaryKey[0].Declaration.TextComparison!.GetHashCode(text),
            _ => _key.GetHashCode(),
        };

        return HashCode.Combine(_entityType, hash);
    }
}
