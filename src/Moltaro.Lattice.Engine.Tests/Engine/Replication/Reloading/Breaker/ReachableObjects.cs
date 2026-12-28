using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.Breaker;

// How many objects of each type can be reached from the ones given, through every field and every array, but not through a
// weak reference, what the process shares or the context of a test. What is counted must stand still meanwhile.
internal static class ReachableObjects
{
    // The queues lead to every timer of the process, and a context to the test that runs.
    private static readonly HashSet<string> Passed = ["System.Threading.TimerQueue", "System.Threading.ExecutionContext"];

    private static readonly ConcurrentDictionary<Type, FieldInfo[]> Fields = [];

    private static readonly ConcurrentDictionary<Type, bool> Leading = [];

    public static Dictionary<Type, int> CountFrom(params object[] roots)
    {
        var counts = new Dictionary<Type, int>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var next = new Stack<object>();
        foreach (var root in roots)
        {
            Meet(root);
        }

        while (next.TryPop(out var met))
        {
            Follow(met);
        }

        return counts;

        void Meet(object? met)
        {
            if (met is null or MemberInfo or Assembly or Module or Thread or CultureInfo || Passed.Contains(met.GetType().FullName ?? "") || !seen.Add(met))
            {
                return;
            }

            counts[met.GetType()] = counts.GetValueOrDefault(met.GetType()) + 1;
            next.Push(met);
        }

        // An object, or a value on its way to the objects it holds.
        void Follow(object met)
        {
            if (met is Array array)
            {
                if (LeadsOn(array.GetType().GetElementType()!))
                {
                    foreach (var element in array)
                    {
                        Take(element);
                    }
                }

                return;
            }

            foreach (var field in Fields.GetOrAdd(met.GetType(), FieldsOf))
            {
                Take(field.GetValue(met));
            }
        }

        void Take(object? value)
        {
            if (value is ValueType)
            {
                Follow(value);
            }
            else
            {
                Meet(value);
            }
        }
    }

    // The fields through which an object can be reached.
    private static FieldInfo[] FieldsOf(Type type)
    {
        var fields = new List<FieldInfo>();
        for (var at = type; at is not null; at = at.BaseType)
        {
            fields.AddRange(at.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(field => LeadsOn(field.FieldType)));
        }

        return [.. fields];
    }

    // A value of the type can hold an object. A type that holds itself, as Int32 does, holds nothing.
    private static bool LeadsOn(Type type)
    {
        if (type.IsPointer || type.IsFunctionPointer || type.IsPrimitive || type.IsEnum || type.IsByRefLike)
        {
            return false;
        }

        return !type.IsValueType || Leading.GetOrAdd(type, value => FieldsOf(value).Length > 0);
    }
}
