namespace Moltaro.Lattice.Measurements.Reference;

// A text as the key of a map of the reference: equal, hashed and ordered by its content in its form, as
// the default comparers of the containers find it. It is the reference to the text and nothing more, so
// a map holds no more for a key than the reference itself.
internal readonly struct TextKey<TText, TForm>(TText text) : IEquatable<TextKey<TText, TForm>>, IComparable<TextKey<TText, TForm>>
    where TText : class
    where TForm : ITextForm<TText>
{
    public TText Text { get; } = text;

    public bool Equals(TextKey<TText, TForm> other) => TForm.Equal(Text, other.Text);

    public override bool Equals(object? obj) => obj is TextKey<TText, TForm> other && Equals(other);

    public override int GetHashCode() => TForm.Hash(Text);

    public int CompareTo(TextKey<TText, TForm> other) => TForm.Compare(Text, other.Text);
}
