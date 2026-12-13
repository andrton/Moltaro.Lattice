using System.Collections;

namespace Moltaro.Lattice.Schema;

// The compiler hands over a completed array and never writes it again.
// Array.AsReadOnly exposes that array through ICollection.SyncRoot.
// Publish only indexed reads and enumeration so a shared schema keeps
// the declarations and order used to compute its fingerprints.
internal sealed class SchemaList<T>(T[] items) : IReadOnlyList<T>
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
