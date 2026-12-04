using Kaos.Collections;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Footprint;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Measurements.Reference;

// The rows and the indexes of one entity type of the managed reference, behind the operations every type
// has: a write of a whole record, a delete, a read by the primary key, by a declared index, of a range,
// and every record in the order of the key. A write keeps the indexes current. The reference is used by
// one thread at a time.
//
// A declared index is a B+tree of Kaos.Collections from its key to the slot of the row: a unique one a
// RankedDictionary, any other a RankedMap, which keeps the entries of one key in the order they were
// added. The engine orders the entries of one key by identity instead, so with equal keys a read with a
// Limit could return other records than the engine's, and the check that compares the reads of the sides
// in order would fail loudly; the fixture and the traces never give two entries of a non-unique index
// the same key. Every read of a range, an exact read of a non-unique index included, starts with
// ElementsFrom at its lower bound and stops at its upper bound itself: ElementsBetween of RankedMap in
// Kaos.Collections 4.1.0 throws ArgumentOutOfRangeException (keys 0 to 299, ElementsBetween(10, 299);
// docs/design/prototype-evidence.md), so the reference never calls it.
internal abstract class ReferenceTable<TText, TForm>(LatticeEntityType entityType, TextPool<TText, TForm> pool)
    where TText : class
    where TForm : ITextForm<TText>
{
    public LatticeEntityType EntityType { get; } = entityType;

    protected TextPool<TText, TForm> Pool { get; } = pool;

    // Inserts the record, whose key no row has; refused with InvalidOperationException otherwise or when a
    // unique index already holds one of its values.
    public abstract void Insert(LatticeRecord record);

    // Writes the record in place of the row of its key, which exists.
    public abstract void Save(LatticeRecord record);

    public abstract void Delete(object key);

    // The record of the key as an owned copy, or null.
    public abstract LatticeRecord? Find(object key);

    // Every record whose index holds the values given, in the order of the index.
    public abstract List<LatticeRecord> Exact(string index, string first, string? second);

    // At most limit records of the index, from the first whose leading part is first, when given, and
    // whose next part is at least from, when given, in the order of the index.
    public abstract List<LatticeRecord> Range(string index, string? first, string? from, int limit);

    // Every record, in the ascending order of the primary key.
    public abstract IEnumerable<LatticeRecord> Records();

    // The instance the row of the key holds for the text given in the field given.
    public abstract object StoredText(object key, string field, string text);

    // The layout count of the rows, their text and collections, and the indexes.
    public abstract void Attribute(Dictionary<FootprintComponentEnum, long> attribution);

    // The text of a write, or the instance the row already holds when its content is the same, so that a
    // write that does not change a text leaves one instance of it, in the row and in its indexes.
    protected static TText Keep(TText? held, string written)
    {
        var form = TForm.From(written);

        return held is not null && TForm.Equal(held, form) ? held : form;
    }

    protected static TextKey<TText, TForm> Key(string text) => new(TForm.From(text));

    protected static string Text(TText text) => TForm.ToText(text);

    protected static InvalidOperationException Refused(string reason) =>
        new($"The managed reference refuses the change: {reason}. The traces never make it refuse; the harness is at fault.");

    // Requires that a removal from an index found its entry. An entry missed would stay in the index and
    // enlarge the reference unseen, since the digest of a side covers its rows and not its indexes.
    protected void Removed(bool removed, string index)
    {
        if (!removed)
        {
            throw Refused($"the index {index} of {EntityType.Name} has no entry for the row");
        }
    }

    // The slots of the entries of a non-unique index whose key equals the one given, in the order of the
    // index.
    protected static IEnumerable<int> Matching<TKey>(RankedMap<TKey, int> index, TKey key)
        where TKey : IComparable<TKey> =>
        index.ElementsFrom(key).TakeWhile(entry => entry.Key.CompareTo(key) == 0).Select(entry => entry.Value);

    // Removes the entry of the key and the slot given from a non-unique index, which has to hold it.
    protected void Remove<TKey>(RankedMap<TKey, int> index, TKey key, int slot, string name) =>
        Removed(((ICollection<KeyValuePair<TKey, int>>)index).Remove(new(key, slot)), name);

    // The text the values of a row hold, not shared: each instance with its own size.
    protected static long Bytes(params TText?[] texts) => texts.Sum(text => text is null ? 0 : TForm.Bytes(text));
}
