namespace Moltaro.Lattice.Measurements.Reference;

// A setting of the reference: its Key, the Section shared from the pool, its Name and Value, and the
// Options as pairs of a key and a value, both shared from the pool, in an array of exactly their count.
internal struct SettingRow<TText>
    where TText : class
{
    public TText Key;

    public TText Section;

    public TText Name;

    public TText Value;

    public KeyValuePair<TText, TText>[] Options;
}
