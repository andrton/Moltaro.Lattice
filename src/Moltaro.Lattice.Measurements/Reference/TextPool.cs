using Moltaro.Lattice.Measurements.Footprint;

namespace Moltaro.Lattice.Measurements.Reference;

// The shared text of the reference: one instance of every value of a Dictionary field, and of the Plain
// values that repeat, the keys and the values of the options of a setting, which every row that holds
// the value references. A value stays in the pool once it entered it: the values of the fixture and of
// the churn trace are the 16 regions, the 16 sections, the 64 permissions and the 32 option texts, 128 in
// all, which are all in use at rest. The pool is the usual interning set: a HashSet presized to those
// 128, whose key is the stored instance itself, found by its content with TryGetValue.
internal sealed class TextPool<TText, TForm>
    where TText : class
    where TForm : ITextForm<TText>
{
    // The distinct texts the pool holds at rest, as listed above.
    private const int Values = 128;

    private readonly HashSet<TextKey<TText, TForm>> _values = new(Values);

    // The instance of the pool for the text given, added when it is new.
    public TText Share(string text)
    {
        var key = new TextKey<TText, TForm>(TForm.From(text));

        if (_values.TryGetValue(key, out var shared))
        {
            return shared.Text;
        }

        _values.Add(key);

        return key.Text;
    }

    // The instances of the pool and the set that finds them.
    public void Attribute(Dictionary<FootprintComponentEnum, long> attribution)
    {
        var bytes = ReferenceLayout.Container(_values);

        foreach (var key in _values)
        {
            bytes += TForm.Bytes(key.Text);
        }

        ReferenceLayout.Add(attribution, FootprintComponentEnum.TextTables, bytes);
    }
}
