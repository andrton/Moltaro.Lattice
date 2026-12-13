using System.Collections;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Storage.Roots;

// Reads and writes a packed Map's scalar pairs using their normalized record types. The layout
// gives the two scalar slices and the bit for a nullable value. With a null the value bytes are zero.
internal sealed class PackedMap<TKey, TValue> : PackedCollection
    where TKey : struct
    where TValue : struct
{
    private readonly MapForm _form;
    private readonly int _keyOffset;
    private readonly int _keyWidth;
    private readonly int _valueOffset;
    private readonly int _valueWidth;
    private readonly byte _nullMask;
    private readonly ReadOnlyMemory<StoredField> _keyParts;
    private readonly ReadOnlyMemory<StoredField> _valueParts;

    public PackedMap(StructureLayout entry, MapForm form)
        : base(entry.Size)
    {
        _form = form;
        ref readonly var value = ref entry.Place(1);
        (_keyOffset, _keyWidth) = entry.PackedSlice(0);
        (_valueOffset, _valueWidth) = entry.PackedSlice(1);
        _keyParts = entry.PackedParts(0);
        _valueParts = entry.PackedParts(1);
        _nullMask = value.IsNullable ? (byte)(1 << value.NullBit) : (byte)0;
    }

    public override int Count(object map) => ((IDictionary)map).Count;

    public override IDisposable OpenEntries(object map)
    {
        if (_nullMask != 0)
        {
            return ((IEnumerable<KeyValuePair<TKey, TValue?>>)map).GetEnumerator();
        }

        return ((IEnumerable<KeyValuePair<TKey, TValue>>)map).GetEnumerator();
    }

    public override void Write(object cursor, int first, Span<byte> records)
    {
        if (_nullMask != 0)
        {
            WriteNullable((IEnumerator<KeyValuePair<TKey, TValue?>>)cursor, records);
            return;
        }

        var entries = (IEnumerator<KeyValuePair<TKey, TValue>>)cursor;
        for (var offset = 0; offset < records.Length; offset += Stride)
        {
            entries.MoveNext();
            var (key, value) = entries.Current;
            var record = records.Slice(offset, Stride);
            StoredReference.WritePacked(record.Slice(_keyOffset, _keyWidth), key, _keyParts);
            StoredReference.WritePacked(record.Slice(_valueOffset, _valueWidth), value, _valueParts);
        }
    }

    private void WriteNullable(IEnumerator<KeyValuePair<TKey, TValue?>> entries, Span<byte> records)
    {
        for (var offset = 0; offset < records.Length; offset += Stride)
        {
            entries.MoveNext();
            var (key, value) = entries.Current;
            var record = records.Slice(offset, Stride);
            var valueBytes = record.Slice(_valueOffset, _valueWidth);
            StoredReference.WritePacked(record.Slice(_keyOffset, _keyWidth), key, _keyParts);

            if (value is { } present)
            {
                record[0] = 0;
                StoredReference.WritePacked(valueBytes, present, _valueParts);
            }
            else
            {
                record[0] = _nullMask;
                valueBytes.Clear();
            }
        }
    }

    public override object Create(int count) => _form.Create(count);

    public override void Read(object map, ReadOnlySpan<byte> records)
    {
        if (_nullMask != 0)
        {
            ReadNullable((Dictionary<TKey, TValue?>)map, records);
            return;
        }

        var result = (Dictionary<TKey, TValue>)map;
        for (var offset = 0; offset < records.Length; offset += Stride)
        {
            var record = records.Slice(offset, Stride);
            var key = StoredReference.ReadPacked<TKey>(record.Slice(_keyOffset, _keyWidth), _keyParts);
            var value = StoredReference.ReadPacked<TValue>(record.Slice(_valueOffset, _valueWidth), _valueParts);
            result.TryAdd(key, value);
        }
    }

    private void ReadNullable(Dictionary<TKey, TValue?> result, ReadOnlySpan<byte> records)
    {
        for (var offset = 0; offset < records.Length; offset += Stride)
        {
            var record = records.Slice(offset, Stride);
            var key = StoredReference.ReadPacked<TKey>(record.Slice(_keyOffset, _keyWidth), _keyParts);
            TValue? value = (record[0] & _nullMask) == 0
                ? StoredReference.ReadPacked<TValue>(record.Slice(_valueOffset, _valueWidth), _valueParts)
                : null;
            result.TryAdd(key, value);
        }
    }
}
