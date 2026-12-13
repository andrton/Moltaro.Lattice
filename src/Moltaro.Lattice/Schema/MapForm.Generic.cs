namespace Moltaro.Lattice.Schema;

// See MapForm. TKey and TValue are the types of the key and the value position; a Map key is
// never nullable.
internal sealed class MapForm<TKey, TValue> : MapForm
    where TKey : notnull
{
    private readonly IEqualityComparer<TKey> _comparer;

    // Strings and composite references carry the equality of their declaration.
    public MapForm(IEqualityComparer<TKey>? comparer)
    {
        _comparer = comparer ?? EqualityComparer<TKey>.Default;
    }

    public override Type ValueType => typeof(Dictionary<TKey, TValue>);

    // Unlike an array of integers, an array of key-value pairs passes only as itself: the
    // runtime takes an array of one struct for an array of another only for integers and
    // enums, and KeyValuePair<TKey, TValue> is neither.
    public override bool IsInput(object value) => value is IEnumerable<KeyValuePair<TKey, TValue>>;

    public override bool IsInputType(Type type) => typeof(IEnumerable<KeyValuePair<TKey, TValue>>).IsAssignableFrom(type);

    public override IEnumerable<KeyValuePair<object?, object?>> Entries(object input)
    {
        foreach (var (key, value) in (IEnumerable<KeyValuePair<TKey, TValue>>)input)
        {
            yield return new(key, value);
        }
    }

    public override object Create(int capacity = 0) => new Dictionary<TKey, TValue>(capacity, _comparer);

    public override bool TryAdd(object map, object key, object? value) =>
        ((Dictionary<TKey, TValue>)map).TryAdd((TKey)key, (TValue)value!);
}
