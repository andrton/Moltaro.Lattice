using System.Collections;
using System.Reflection;
using Moltaro.Lattice.Measurements.Footprint;
using Moltaro.Lattice.TestSupport.Memory;

namespace Moltaro.Lattice.Measurements.Reference;

// The layout count of the managed reference, for the attribution of its footprint to components: each
// part sized by the layout of a 64-bit runtime (RuntimeLayout), never measured. It reads the fields of a
// container of Arc.Collections, whose arrays are private, when the footprint is attributed, after the
// measurement and on no path of a read or a write.
internal static class ReferenceLayout
{
    public static void Add(Dictionary<FootprintComponentEnum, long> attribution, FootprintComponentEnum component, long bytes) =>
        attribution[component] = attribution.GetValueOrDefault(component) + bytes;

    // A container object and every array its fields hold, by their lengths.
    public static long Container(object container)
    {
        var bytes = RuntimeLayout.ObjectBytes(container.GetType());

        for (var level = container.GetType(); level is not null; level = level.BaseType)
        {
            foreach (var field in level.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (field.GetValue(container) is Array array)
                {
                    bytes += RuntimeLayout.ArrayBytes(array.GetType().GetElementType()!, array.Length);
                }
            }
        }

        return bytes;
    }

    // An ordered map of Arc.Collections: the map and its arrays, and an object of the node type for each
    // of its entries.
    public static long OrderedMap(object map, Type node, int count) => Container(map) + count * RuntimeLayout.ObjectBytes(node);

    // An array of the element type and length, none for the empty array, which the runtime shares.
    public static long Array(Type element, ICollection? array) =>
        array is null || array.Count == 0 ? 0 : RuntimeLayout.ArrayBytes(element, array.Count);
}
