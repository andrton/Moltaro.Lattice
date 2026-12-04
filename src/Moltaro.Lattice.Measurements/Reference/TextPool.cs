using Arc.Collections;
using Moltaro.Lattice.Measurements.Footprint;

namespace Moltaro.Lattice.Measurements.Reference;

// The shared text of the reference: one instance of every value of a Dictionary field, and of the Plain
// values that repeat, the keys and the values of the options of a setting, which every row that holds
// the value references. A value stays in the pool once it entered it: the values of the fixture and of
// the churn trace are the 16 regions, the 16 sections, the 64 permissions and the 32 option texts, which
// are all in use at rest. The pool is a hash map of Arc.Collections from the content to its instance.
internal sealed class TextPool<TText, TForm>
    where TText : class
    where TForm : ITextForm<TText>
{
    private readonly UnorderedMapSlim<TextKey<TText, TForm>, TText> _values = new(256);

    // The instance of the pool for the text given, added when it is new.
    public TText Share(string text)
    {
        var form = TForm.From(text);
        ref var shared = ref _values.GetValueRefOrAddDefault(new TextKey<TText, TForm>(form), out var exists);

        if (!exists)
        {
            shared = form;
        }

        return shared!;
    }

    // The instances of the pool and the map that finds them.
    public void Attribute(Dictionary<FootprintComponentEnum, long> attribution)
    {
        var bytes = ReferenceLayout.Container(_values);

        foreach (var (key, _) in _values)
        {
            bytes += TForm.Bytes(key.Text);
        }

        ReferenceLayout.Add(attribution, FootprintComponentEnum.TextTables, bytes);
    }
}
