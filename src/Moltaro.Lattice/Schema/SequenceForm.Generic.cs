namespace Moltaro.Lattice.Schema;

// See SequenceForm. T is the type of the element position.
internal sealed class SequenceForm<T> : SequenceForm
{
    private readonly bool _isSet;
    private readonly IEqualityComparer<T> _comparer;

    // Strings and composite references carry the equality of their declaration.
    public SequenceForm(bool isSet, IEqualityComparer<T>? comparer)
    {
        _isSet = isSet;
        _comparer = comparer ?? EqualityComparer<T>.Default;
    }

    public override Type ValueType => _isSet ? typeof(HashSet<T>) : typeof(List<T>);

    // An array that passes as an IEnumerable<T> is taken by the rule of ArrayElements: an array
    // of a class derived from T, whose elements are T, is; a uint[] passing for an int[], whose
    // elements would be read as other values, is not. Any other sequence of T yields values of
    // T.
    public override bool IsInput(object value) =>
        value is IEnumerable<T> && (value is not Array array || ArrayElements.AreReadAsTheyAre(array.GetType(), typeof(T)));

    public override bool IsInputType(Type type) =>
        typeof(IEnumerable<T>).IsAssignableFrom(type) && (!type.IsArray || ArrayElements.AreReadAsTheyAre(type, typeof(T)));

    public override IEnumerable<object?> Elements(object input)
    {
        foreach (var element in (IEnumerable<T>)input)
        {
            yield return element;
        }
    }

    public override object Create(int capacity = 0) => _isSet ? new HashSet<T>(capacity, _comparer) : new List<T>(capacity);

    public override int Count(object collection) => ((ICollection<T>)collection).Count;

    public override void Add(object collection, object? element) => ((ICollection<T>)collection).Add((T)element!);
}
