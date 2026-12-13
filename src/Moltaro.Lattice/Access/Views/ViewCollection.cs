using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access.Values;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Access.Views;

// The original descriptor of a collection, relative to the block that holds it.
// Both the holder and the records found through it live in the caller's read epoch.
internal readonly ref struct ViewCollection(object entryLayout, ReadOnlySpan<byte> holder, int descriptorOffset, int count)
{
    public object EntryLayout { get; } = entryLayout;

    public ReadOnlySpan<byte> Holder { get; } = holder;

    public int DescriptorOffset { get; } = descriptorOffset;

    public int Count { get; } = count;

    // Unlike a retained search boundary, an immediate probe can borrow a
    // typed key. A preboxed key and a typed null use the ordinary binding.
    public int Find<T>(IViewStorage storage, LatticeValueDeclaration declaration, T value, string field, string parameter)
    {
        if (typeof(T) == typeof(PrimaryKey))
        {
            return FindComposite(storage, declaration, Unsafe.As<T, PrimaryKey>(ref value), field, parameter);
        }

        if (typeof(T) == typeof(PrimaryKey?) && Unsafe.As<T, PrimaryKey?>(ref value) is { } present)
        {
            return FindComposite(storage, declaration, present, field, parameter);
        }

        var supplied = IndexValue.Of(value);
        if (supplied.IsNull && !declaration.IsNullable)
        {
            throw new ArgumentException($"A {field} cannot be null.", parameter);
        }

        var probe = supplied.Bind(declaration, field, parameter);
        return storage.FindEntry(this, probe);
    }

    private int FindComposite(IViewStorage storage, LatticeValueDeclaration declaration, in PrimaryKey key, string field, string parameter)
    {
        if (declaration.ScalarType != LatticeFieldTypeEnum.Reference || !FieldValues.ValidLookup(declaration.Target!, key))
        {
            throw FieldValues.CannotBeUsed(declaration, field, key, parameter);
        }

        return storage.FindEntry(this, key);
    }

    public bool MoveNext(ref int ordinal)
    {
        if (ordinal < Count)
        {
            ordinal++;
        }

        return ordinal < Count;
    }

    public void RequireCurrent(int ordinal)
    {
        if ((uint)ordinal >= (uint)Count)
        {
            throw new InvalidOperationException("The enumerator has no current entry.");
        }
    }
}
