namespace Moltaro.Lattice;

/// <summary>
/// An immutable key of two or more fields, reusable across threads. Pass the fields
/// in <see cref="Schema.LatticeEntityType.PrimaryKey"/> order. For a single field use
/// its scalar value directly. The default value has no parts and is never a valid key.
/// </summary>
/// <remarks>
/// Equality here distinguishes integer widths and uses ordinal text. The database instead
/// accepts integers that fit each declared width and uses each field's text comparison.
/// A lookup requires every field and well-formed text. A stored reference returns the
/// declared CLR types. No lookup parses text or follows a reference implicitly.
/// Direct primary-key lookup does not box the key. For the cost of capturing a
/// composite reference in a secondary search, see <see cref="Access.IndexKey"/>
/// and <see cref="Access.IndexBound"/>.
/// </remarks>
public readonly struct PrimaryKey : IEquatable<PrimaryKey>
{
    // Four 32-byte slots fit in one 144-byte box for secondary searches (X8).
    // Scalar slots are a prefix. A wide key uses just the first slot to own
    // the complete array (X7), so neither form needs a separate count.
    private readonly LatticeKeyPart _first;
    private readonly LatticeKeyPart _second;
    private readonly LatticeKeyPart _third;
    private readonly LatticeKeyPart _fourth;

    private PrimaryKey(ReadOnlySpan<LatticeKeyPart> parts, LatticeKeyPart[]? owned)
    {
        if (parts.Length > 4)
        {
            _first = LatticeKeyPart.Wide(owned ?? parts.ToArray());
            return;
        }

        _first = parts[0];
        _second = parts[1];
        if (parts.Length >= 3)
        {
            _third = parts[2];
        }

        if (parts.Length == 4)
        {
            _fourth = parts[3];
        }
    }

    /// <summary>
    /// Copies the supplied parts. Up to four parts are held inline. A wider key owns
    /// one array which a caller can reuse by keeping the key.
    /// </summary>
    /// <exception cref="ArgumentException">Fewer than two parts or a default part was supplied.</exception>
    public static PrimaryKey Create(params ReadOnlySpan<LatticeKeyPart> parts)
    {
        if (parts.Length < 2)
        {
            throw new ArgumentException("A composite key requires at least two parts.", nameof(parts));
        }

        foreach (ref readonly var part in parts)
        {
            if (!part.IsScalar)
            {
                throw new ArgumentException("A default key part has no value.", nameof(parts));
            }
        }

        return new PrimaryKey(parts, owned: null);
    }

    // The caller validated each part and gives up the array.
    internal static PrimaryKey FromOwned(LatticeKeyPart[] parts) => new(parts, parts);

    /// <summary>The number of parts, zero for the default key.</summary>
    public int Count
    {
        get
        {
            if (!_first.IsScalar)
            {
                return _first.Parts.Length;
            }

            if (_fourth.IsScalar)
            {
                return 4;
            }

            return _third.IsScalar ? 3 : 2;
        }
    }

    /// <summary>Returns a part in its exact CLR type without numeric conversion.</summary>
    /// <param name="index">The zero-based position in the key.</param>
    /// <exception cref="ArgumentOutOfRangeException">The position is outside the key.</exception>
    /// <exception cref="InvalidCastException">The part does not have the requested type.</exception>
    public T Get<T>(int index)
    {
        if ((uint)index >= (uint)Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        return Part(index).Get<T>();
    }

    // The write budget counts an owned array only for a key stored out of line.
    internal int ArrayLength => _first.Parts.Length;

    // The caller has checked the index against Count.
    internal LatticeKeyPart Part(int index)
    {
        if (!_first.IsScalar)
        {
            return _first.Parts[index];
        }

        return index switch
        {
            0 => _first,
            1 => _second,
            2 => _third,
            _ => _fourth,
        };
    }

    /// <summary>Compares every part in order, including its type. Two default keys are equal.</summary>
    public bool Equals(PrimaryKey other)
    {
        var count = Count;
        if (count != other.Count)
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            if (!Part(index).SameValue(other.Part(index)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether the object is a key with equal parts in the same order.</summary>
    public override bool Equals(object? obj) => obj is PrimaryKey other && Equals(other);

    /// <summary>Hashes all parts in order, including their types and ordinal spelling.</summary>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        var count = Count;
        for (var index = 0; index < count; index++)
        {
            Part(index).AddTo(ref hash);
        }

        return hash.ToHashCode();
    }
}
