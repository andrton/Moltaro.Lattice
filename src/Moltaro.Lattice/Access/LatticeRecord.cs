using Moltaro.Lattice.Access.Values;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Access;

/// <summary>
/// An entity without a .NET class: the values of its fields, accessed by field name.
/// </summary>
/// <remarks>
/// <para>
/// A record is an owned copy, exactly like an entity object: reading returns a new record,
/// and changing a record changes nothing in the database until it is submitted by a write.
/// A record is not safe to change from several threads.
/// </para>
/// <para>
/// <b>What a record keeps of what it is given.</b> A record copies every value that is set
/// into it, at every depth, and holds nothing of the caller's. A collection is rebuilt as the
/// record's own <see cref="List{T}"/>, <see cref="Dictionary{TKey, TValue}"/> or
/// <see cref="HashSet{T}"/> with the comparers of the schema, and so are the collections
/// inside it. A <see cref="LatticeOwnedValue"/> is copied field by field, as if each of its
/// fields were set again, so what it holds is copied and checked in the same way. A byte
/// array is copied. A change made afterwards to the value that was given, to the
/// collection, the owned value or the array, is not seen through the record, and one owned
/// value set into two records, or twice into one collection, gives independent copies.
/// </para>
/// <para>
/// <b>What a record returns is its own, and the same object every time:</b> the collection,
/// the owned value or the byte array it holds. A change made through it is a change of the
/// record, and that is how a value inside a record is edited after it was set:
/// <c>record.Get&lt;LatticeOwnedValue&gt;("Home")["City"] = "Lviv"</c>. A change made
/// through a returned collection is not checked when it is made: a value added to it, an
/// owned value included, is neither copied nor checked then, and the write validates and
/// copies it. A record made invalid that way, such as by a <see langword="null"/> added
/// where none is allowed, is refused with <see cref="LatticeErrorEnum.ValidationFailed"/>
/// when it is written.
/// </para>
/// <para>
/// <b>A record is not the boundary of the database.</b> The boundary is a write, through a
/// set or by adding to a write batch, and a read. A write validates the record again and
/// copies it at every depth, owned values and byte arrays included. A write through a set
/// reads the record while the call runs, so the record must not change until the write
/// completes, as <see cref="ILatticeSet"/> says; adding to a write batch copies it when it is
/// added. Nothing changed in the record afterwards reaches what was submitted. What a read
/// returns shares nothing with the database or with another read, but for an empty byte array,
/// which is the one empty array of .NET, <see cref="Array.Empty{T}"/>, that no caller can change.
/// </para>
/// </remarks>
public sealed class LatticeRecord
{
    private readonly object?[] _values;

    /// <summary>
    /// Creates an empty record of the given entity type. Set its fields, then insert it.
    /// </summary>
    /// <param name="entityType">The entity type, taken from the database schema.</param>
    public LatticeRecord(LatticeEntityType entityType)
    {
        ArgumentNullException.ThrowIfNull(entityType);
        EntityType = entityType;
        _values = new object?[entityType.FieldsByOrdinal.Length];
    }

    /// <summary>The entity type the record belongs to.</summary>
    public LatticeEntityType EntityType { get; }

    /// <summary>
    /// Gets or sets the value of a field. A value has the field's .NET type, see
    /// <see cref="LatticeValueDeclaration.ValueType"/>, which also says what is accepted for an
    /// owned value and a collection. Getting returns what the record holds, the same object
    /// every time; setting stores a copy of the value, as the remarks of the class say.
    /// </summary>
    /// <remarks>
    /// A value given by itself, the value of a field here or in a <see cref="LatticeOwnedValue"/>,
    /// is taken by the one rule of a part of a search key, see <see cref="IndexKey"/>, and held as
    /// the .NET type of the field: a value of that type; an integer of another width that fits;
    /// any integer for a Decimal; an integer that a Float32 or a Float64 holds exactly; a Float32
    /// for a Float64; a Float64 for a Float32 when it converts back to itself, with NaN, an
    /// infinity and the sign of zero kept. Nothing else is converted, 42.0 for an integer field
    /// included. For a composite Reference supply a <see cref="PrimaryKey"/> in target key
    /// order. Each integer is converted to the declared width if it fits. A wrong key shape,
    /// type or range throws <see cref="ArgumentException"/> at assignment. The record
    /// defers checks for malformed text and disallowed enum codes until the write.
    /// A collection must have the declared element, key and value types. A List of Int64
    /// rejects a <c>List&lt;int&gt;</c>, and a Map of Int64 keys rejects <see cref="int"/> keys.
    /// For a composite Reference in any of these positions, assignment converts fitting
    /// integer parts inside each <see cref="PrimaryKey"/> to their declared widths. Use
    /// the declared .NET type of the part with <see cref="PrimaryKey.Get{T}(int)"/>.
    /// A collection accepts an element of a class derived from its declared element
    /// type, including when the collection is supplied as an array. An array whose
    /// elements the runtime would read as other values is refused, at any depth, although the
    /// runtime lets it pass for a sequence of the declared type: an array of integers or of an
    /// enum that stands for an array of another type of the same size, such as a
    /// <c>uint[]</c> given for a List of Int32. A Binary value is a <c>byte[]</c> and nothing
    /// else.
    /// </remarks>
    /// <param name="fieldName">The field name declared in the schema.</param>
    /// <exception cref="ArgumentException">
    /// The entity type has no such field, or the value does not match the declaration of the
    /// field: it is of another type, an owned value of another owned type, or a collection
    /// whose element, key or value type is not the declared one, as the remarks say, that
    /// holds <see langword="null"/> where its declaration does not allow it, or that gives a
    /// Map key twice. An owned value is checked as if each of its fields were set again, so one
    /// made invalid through a collection it returned is refused here. The message names the
    /// field whose value does not match its declaration: for an owned value, the field of the
    /// owned value, as if that field were set by itself.
    /// </exception>
    public object? this[string fieldName]
    {
        get => _values[Field(fieldName).Ordinal];
        set
        {
            var field = Field(fieldName);
            _values[field.Ordinal] = value is null ? null : RecordValues.Accept(field, EntityType.Name, value);
        }
    }

    /// <summary>
    /// Gets the value of a field as <typeparamref name="T"/>; the default value when the
    /// field is <see langword="null"/>. It returns what the indexer returns: a collection, an
    /// owned value or a byte array is the object the record holds, the same every time.
    /// </summary>
    /// <typeparam name="T">The .NET type of the field value.</typeparam>
    /// <param name="fieldName">The field name declared in the schema.</param>
    /// <exception cref="ArgumentException">The entity type has no such field.</exception>
    /// <exception cref="InvalidCastException">The field value is not a <typeparamref name="T"/>.</exception>
    public T? Get<T>(string fieldName) => this[fieldName] is { } value ? (T)value : default;

    // Record -> values to store, checked against the schema at every depth. It shares the byte arrays of
    // the fields of the entity, which the engine reads while the write runs (RecordValues.Submit).
    internal object?[] ValuesForWrite() => RecordValues.Submit(EntityType, _values);

    // The values the record holds, by LatticeField.Ordinal, for a read that fills a new record in
    // place: the engine, which puts into it values it has made for this record alone, each in the
    // form LatticeValueDeclaration.ValueType gives, so that nothing is copied twice.
    internal object?[] Values => _values;

    // For an entity type with a version: the version of the state given, which a read fills and a successful
    // write leaves in the record it was passed (VersionValues.ValueOf).
    internal void SetVersion(in RevisionParts state)
    {
        var version = EntityType.Version!;
        _values[version.Ordinal] = VersionValues.ValueOf(version, state);
    }

    // For an entity type with a version: what a replace or a delete given the record expects of the state it
    // finds, from the version the record holds.
    internal ExpectedState ExpectedVersion()
    {
        var version = EntityType.Version!;
        return VersionValues.Expected(version, _values[version.Ordinal]);
    }

    private LatticeField Field(string fieldName)
    {
        ArgumentNullException.ThrowIfNull(fieldName);
        return EntityType.TryGetField(fieldName, out var field)
            ? field
            : throw new ArgumentException($"Entity type '{EntityType.Name}' has no field '{fieldName}'.", nameof(fieldName));
    }
}
