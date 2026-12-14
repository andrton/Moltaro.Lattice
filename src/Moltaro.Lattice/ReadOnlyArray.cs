using System.Collections;

namespace Moltaro.Lattice;

// The caller hands over a completed array and never writes it again.
// Expose only indexed reads and enumeration. Array.AsReadOnly would
// leak the mutable array through ICollection.SyncRoot.
internal sealed class ReadOnlyArray<T>(T[] items) : IReadOnlyList<T>
{
    public int Count => items.Length;

    public T this[int index]
    {
        get
        {
            if ((uint)index >= (uint)items.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            return items[index];
        }
    }

    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)items).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
