namespace Moltaro.Lattice.TestSupport.Indexes;

// One end of a range of a search of the model: a value, and whether it belongs to the range.
internal sealed record RangeEnd(object Value, bool Inclusive)
{
    public static RangeEnd Including(object value) => new(value, Inclusive: true);

    public static RangeEnd Excluding(object value) => new(value, Inclusive: false);
}
