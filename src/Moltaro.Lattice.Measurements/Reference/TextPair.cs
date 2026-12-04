namespace Moltaro.Lattice.Measurements.Reference;

// The key of a compound index of two text fields, compared by its parts in order: the first, then the
// second. A pair whose second part is the empty text comes before every pair of its first part, which is
// where a read by the leading part starts.
internal readonly struct TextPair<TText, TForm>(TText first, TText second) : IComparable<TextPair<TText, TForm>>
    where TText : class
    where TForm : ITextForm<TText>
{
    public TText First { get; } = first;

    public TText Second { get; } = second;

    public int CompareTo(TextPair<TText, TForm> other)
    {
        var first = TForm.Compare(First, other.First);

        return first != 0 ? first : TForm.Compare(Second, other.Second);
    }
}
