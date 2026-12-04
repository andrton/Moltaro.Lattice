using System.Reflection;
using System.Runtime.CompilerServices;

namespace Moltaro.Lattice.TestSupport.Memory;

// The size of an array and of an object of a class by the layout of a 64-bit runtime, from their .NET
// types alone and never from the engine's own arithmetic: the tests of the engine and the measurement
// program size what an instance holds by it, independently of the budget that charges it.
internal static class RuntimeLayout
{
    // An array is an object header and a method table, 8 bytes each, and its length, padded to 8
    // bytes; its elements follow and the whole is rounded up to 8 bytes.
    public const int ArrayHeaderBytes = 24;

    public static long ArrayBytes(Type element, int length) => Align(ArrayHeaderBytes + (long)length * ElementBytes(element));

    // A reference or a pointer takes 8 bytes; a value type takes its own size.
    public static long ElementBytes(Type element) =>
        element.IsValueType && !element.IsPointer ? RuntimeHelpers.SizeOf(element.TypeHandle) : IntPtr.Size;

    // An object of a class is its header and method table and its instance fields, rounded up to
    // 8 bytes; the runtime orders the fields by size, so they leave no gap between them.
    public static long ObjectBytes(Type type)
    {
        var fields = 0L;
        for (var level = type; level is not null; level = level.BaseType)
        {
            foreach (var field in level.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                fields += field.FieldType.IsPointer ? IntPtr.Size : ElementBytes(field.FieldType);
            }
        }

        return Align(2L * IntPtr.Size + fields);
    }

    // A string is an object header and a method table, its length of 4 bytes and its characters of 2
    // bytes each with a terminating one, rounded up to 8 bytes.
    public static long StringBytes(int length) => Align(2L * IntPtr.Size + sizeof(int) + 2L * (length + 1));

    private static long Align(long bytes) => (bytes + IntPtr.Size - 1) / IntPtr.Size * IntPtr.Size;
}
