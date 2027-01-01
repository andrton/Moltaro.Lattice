using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.Checkpoints;

// What the engine has lent to a save of the base, as the provider holds it, beside a copy of every byte made when the call
// began.
internal sealed class SaveLoan
{
    private readonly ReadOnlyMemory<long> _removed;
    private readonly ReadOnlyMemory<LatticeSavedRoot> _roots;
    private readonly long[] _removedThen;
    private readonly (int TypeId, byte[] Key, long RootId, byte[] Image)[] _rootsThen;

    public SaveLoan(ControlledProvider provider)
    {
        (_removed, _roots) = provider.LentToSave;
        _removedThen = _removed.ToArray();
        _rootsThen = [.. _roots.ToArray().Select(root => (root.TypeId, root.Key.ToArray(), root.RootId, root.Image.ToArray()))];
    }

    public int Removed => _removedThen.Length;
    public int Roots => _rootsThen.Length;

    // The bytes of the images alone, the least that stays charged while they are lent.
    public long ImagesLength => _rootsThen.Sum(root => root.Image.LongLength);

    public void ExpectIntact(string when)
    {
        Assert.True(_removed.Span.SequenceEqual(_removedThen), $"The removals lent to the save changed {when}.");
        for (var place = 0; place < _rootsThen.Length; place++)
        {
            var now = _roots.Span[place];
            var (typeId, key, rootId, image) = _rootsThen[place];
            Assert.True(now.TypeId == typeId && now.RootId == rootId, $"Root {place} lent to the save changed {when}.");
            Assert.True(now.Key.Span.SequenceEqual(key), $"The key of root {place} lent to the save changed {when}.");
            Assert.True(now.Image.ToArray().AsSpan().SequenceEqual(image), $"The image of root {place} lent to the save changed {when}.");
        }
    }

    // The arrays behind the loan of the provider, without holding them. Not inlined, so that no frame of the test keeps one.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static WeakReference[] ArraysOf(ControlledProvider provider)
    {
        var (removed, roots) = provider.LentToSave;
        List<WeakReference> arrays = [new(ArrayOf(removed)), new(ArrayOf(roots))];
        foreach (var root in roots.Span)
        {
            arrays.Add(new(ArrayOf(root.Key)));
            foreach (var piece in root.Image)
            {
                arrays.Add(new(ArrayOf(piece)));
            }
        }

        provider.LentToSave = default;
        return [.. arrays];
    }

    private static T[] ArrayOf<T>(ReadOnlyMemory<T> memory)
    {
        Assert.True(MemoryMarshal.TryGetArray(memory, out var segment), "What was lent is not an array.");
        return segment.Array!;
    }
}
