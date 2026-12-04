using System.Collections;
using System.Reflection;
using Moltaro.Lattice.Measurements.Footprint;
using Moltaro.Lattice.TestSupport.Memory;

namespace Moltaro.Lattice.Measurements.Reference;

// The layout count of the managed reference, for the attribution of its footprint to components: each
// part sized by the layout of a 64-bit runtime (RuntimeLayout), never measured. It reads the private
// fields of the hash maps and of the B+trees of Kaos.Collections when the footprint is attributed, after
// the measurement and on no path of a read or a write.
internal static class ReferenceLayout
{
    public static void Add(Dictionary<FootprintComponentEnum, long> attribution, FootprintComponentEnum component, long bytes) =>
        attribution[component] = attribution.GetValueOrDefault(component) + bytes;

    // A container object and every array its fields hold, by their lengths.
    public static long Container(object container) =>
        RuntimeLayout.ObjectBytes(container.GetType()) + Arrays(container).Sum(array => RuntimeLayout.ArrayBytes(array.GetType().GetElementType()!, array.Length));

    // A primary map presized to the fixture, which holds count entries: the map object and, of each array
    // its fields hold, the slots up to count under Indexes, and the slots beyond them, which hold no entry,
    // under UnusedCapacity, as the unused rows of a table are.
    public static void PrimaryMap(Dictionary<FootprintComponentEnum, long> attribution, object map, int count)
    {
        var used = RuntimeLayout.ObjectBytes(map.GetType());
        var unused = 0L;

        foreach (var array in Arrays(map))
        {
            var element = array.GetType().GetElementType()!;
            var whole = RuntimeLayout.ArrayBytes(element, array.Length);
            var filled = RuntimeLayout.ArrayBytes(element, Math.Min(array.Length, count));

            used += filled;
            unused += whole - filled;
        }

        Add(attribution, FootprintComponentEnum.Indexes, used);
        Add(attribution, FootprintComponentEnum.UnusedCapacity, unused);
    }

    // The arrays the fields of a container hold, its base types' included.
    private static IEnumerable<Array> Arrays(object container) => Fields(container).OfType<Array>();

    // The objects the fields of an object reference, its base types' fields included; a field of a value
    // type is not one, nor is a field that holds null.
    private static IEnumerable<object> Fields(object item)
    {
        for (var level = item.GetType(); level is not null; level = level.BaseType)
        {
            foreach (var field in level.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (!field.FieldType.IsValueType && field.GetValue(item) is { } value)
                {
                    yield return value;
                }
            }
        }
    }

    // A B+tree of Kaos.Collections: the tree, its branches and leaves, and the lists and arrays they hold,
    // each object once. A tree holds no presized capacity: its nodes are made as entries arrive. The texts
    // its keys reference are the rows' and the pool's, and its comparer is shared, so neither is followed:
    // only objects of the package, lists and arrays are.
    public static long Tree(object tree)
    {
        var package = tree.GetType().Assembly;
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<object>([tree]);
        var bytes = 0L;

        bool Followed(object item) =>
            item.GetType().Assembly == package || item.GetType() is { IsGenericType: true } type && type.GetGenericTypeDefinition() == typeof(List<>);

        while (pending.TryPop(out var item))
        {
            if (!seen.Add(item))
            {
                continue;
            }

            if (item is Array array)
            {
                var elementType = array.GetType().GetElementType()!;

                bytes += RuntimeLayout.ArrayBytes(elementType, array.Length);

                // The elements of a value type are in the array's bytes already.
                if (elementType.IsValueType)
                {
                    continue;
                }

                foreach (var element in array)
                {
                    if (element is not null && Followed(element))
                    {
                        pending.Push(element);
                    }
                }

                continue;
            }

            bytes += RuntimeLayout.ObjectBytes(item.GetType());

            foreach (var value in Fields(item))
            {
                if (value is Array || Followed(value))
                {
                    pending.Push(value);
                }
            }
        }

        return bytes;
    }

    // An array of the element type and length, none for the empty array, which the runtime shares.
    public static long Array(Type element, ICollection? array) =>
        array is null || array.Count == 0 ? 0 : RuntimeLayout.ArrayBytes(element, array.Count);
}
