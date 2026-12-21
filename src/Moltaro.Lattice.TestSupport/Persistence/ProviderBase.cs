using System.Buffers;
using Xunit;

namespace Moltaro.Lattice.TestSupport.Persistence;

// The saved base of a provider, each scenario in a fresh store: one row per entity type and key,
// removals by root ID that never touch a later lifetime of the key, keys of any length, images of
// any size, and a position that only moves forward and never past the committed sequence.
internal static class ProviderBase
{
    public static async Task SaveReadAndMoveAsync(ILatticePersistenceProvider provider)
    {
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(0UL, session.HeadAtOpen.BaseSequence);
            Assert.True(session.HeadAtOpen.BaseState.IsEmpty);
            Assert.Empty(await ReadAsync(session, token));
            var decisions = new[] { ProviderWrites.Success(ProviderWrites.Admission(1)), ProviderWrites.Success(ProviderWrites.Admission(2)) };
            Assert.Equal(2UL, await session.CommitAsync(0, 2, new byte[] { 1 }, decisions, ProgressReports.Ignored, token));

            // The same key bytes under another entity type are another row.
            await session.SaveBaseAsync(default, new[] { Root(1, [1], 1, [10]), Root(1, [2], 2, [20, 21]), Root(2, [1], 3, [30]) }, ProgressReports.Ignored, token);
            AssertImages([[10], [20, 21], [30]], await ReadAsync(session, token));

            // A later lifetime of a key replaces its row whatever the order, and a removal of the
            // earlier lifetime then removes nothing.
            await session.SaveBaseAsync(new long[] { 2 }, new[] { Root(1, [2], 4, [40]) }, ProgressReports.Ignored, token);
            await session.SaveBaseAsync(new long[] { 2 }, default, ProgressReports.Ignored, token);
            AssertImages([[10], [40], [30]], await ReadAsync(session, token));

            await session.SaveBaseAsync(new long[] { 1, 3, 99 }, default, ProgressReports.Ignored, token);
            AssertImages([[40]], await ReadAsync(session, token));

            // Within one save a later root of a key replaces an earlier one.
            await session.SaveBaseAsync(default, new[] { Root(1, [5], 5, [50]), Root(1, [5], 6, [60]) }, ProgressReports.Ignored, token);
            AssertImages([[40], [60]], await ReadAsync(session, token));

            await session.MoveBaseAsync(1, new byte[] { 7 }, token);
            await session.MoveBaseAsync(2, new byte[] { 8 }, token);
            await session.MoveBaseAsync(2, new byte[] { 9 }, token);
        }, create: true);

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(2UL, session.HeadAtOpen.Sequence);
            Assert.Equal(2UL, session.HeadAtOpen.BaseSequence);
            Assert.Equal([9], session.HeadAtOpen.BaseState.ToArray());
            AssertImages([[40], [60]], await ReadAsync(session, token));
            await foreach (var entry in session.ReadJournalAsync(2, 2, token))
            {
                Assert.Fail($"The journal after the position holds the entry {entry.Sequence}.");
            }
        });
    }

    public static async Task RefusedMovesAsync(ILatticePersistenceProvider provider)
    {
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            var decisions = new[] { ProviderWrites.Success(ProviderWrites.Admission(1)), ProviderWrites.Success(ProviderWrites.Admission(2)) };
            await session.CommitAsync(0, 2, new byte[] { 1 }, decisions, ProgressReports.Ignored, token);
            await session.MoveBaseAsync(1, new byte[] { 1 }, token);
        }, create: true);

        foreach (var sequence in new ulong[] { 0, 3 })
        {
            await ProviderWrites.InSessionAsync(provider, async (session, token) =>
            {
                var failure = await Assert.ThrowsAsync<LatticeException>(() =>
                    session.MoveBaseAsync(sequence, new byte[] { 2 }, token).AsTask());
                Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
            });
        }

        await ProviderWrites.InSessionAsync(provider, (session, _) =>
        {
            Assert.Equal(1UL, session.HeadAtOpen.BaseSequence);
            Assert.Equal([1], session.HeadAtOpen.BaseState.ToArray());
            return Task.CompletedTask;
        });
    }

    // Keys at either side of the length a provider can index as they are, and far beyond it:
    // two keys that differ in their last byte only are two rows, and an equal key is one.
    public static async Task KeysOfAnyLengthAsync(ILatticePersistenceProvider provider)
    {
        int[] lengths = [1, 2047, 2048, 2049, 3000, 300_000];
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            var roots = new List<LatticeSavedRoot>();
            var id = 0L;
            foreach (var length in lengths)
            {
                roots.Add(Root(1, Key(length, 0), ++id, [(byte)id]));
                roots.Add(Root(1, Key(length, 1), ++id, [(byte)id]));
            }

            await session.SaveBaseAsync(default, roots.ToArray(), ProgressReports.Ignored, token);
            AssertImages([.. roots.Select(root => root.Image.ToArray())], await ReadAsync(session, token));

            var replaced = lengths.Select((length, index) => Root(1, Key(length, 0), 100 + index, [(byte)(100 + index)])).ToArray();
            await session.SaveBaseAsync(default, replaced, ProgressReports.Ignored, token);
            await session.SaveBaseAsync(new long[] { 100, 105 }, default, ProgressReports.Ignored, token);
            byte[][] expected = [.. roots.Where(root => root.RootId % 2 == 0).Select(root => root.Image.ToArray()), [101], [102], [103], [104]];
            AssertImages(expected, await ReadAsync(session, token));
        }, create: true);
    }

    // An image larger than a provider's own pieces, given in several segments, comes back whole.
    public static async Task LargeImagesAsync(ILatticePersistenceProvider provider)
    {
        var large = new byte[3 * 1024 * 1024 + 7];
        new Random(5).NextBytes(large);
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            var image = JournalSegment.Pair(large.AsMemory(0, 1000).ToArray(), large.AsMemory(1000).ToArray());
            await session.SaveBaseAsync(default, new[] { new LatticeSavedRoot(1, new byte[] { 1 }, 1, image) }, ProgressReports.Ignored, token);
        }, create: true);

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(large, Assert.Single(await ReadAsync(session, token)));
        });
    }

    // A base of many images, small ones beside ones larger than any buffer a provider reads with, each
    // comes back whole and as itself, whatever its neighbours.
    public static async Task ImagesOfMixedSizesAsync(ILatticePersistenceProvider provider)
    {
        int[] sizes = [1, 100, 8_191, 8_192, 8_193, 70_000, 1, 300_000, 2_000_000];
        var random = new Random(29);
        var roots = new List<LatticeSavedRoot>();
        for (var id = 1; id <= 4 * sizes.Length; id++)
        {
            var image = new byte[sizes[id % sizes.Length]];
            random.NextBytes(image);
            roots.Add(Root(1, BitConverter.GetBytes(id), id, image));
        }

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await session.SaveBaseAsync(default, roots.ToArray(), ProgressReports.Ignored, token);
        }, create: true);

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            AssertImages([.. roots.Select(root => root.Image.ToArray())], await ReadAsync(session, token));
        });
    }

    public static async Task<List<byte[]>> ReadAsync(ILatticePersistenceSession session, CancellationToken token)
    {
        var images = new List<byte[]>();
        await foreach (var image in session.ReadBaseAsync(token))
        {
            images.Add(image.ToArray());
        }

        return images;
    }

    private static LatticeSavedRoot Root(int typeId, byte[] key, long rootId, byte[] image) =>
        new(typeId, key, rootId, new ReadOnlySequence<byte>(image));

    private static byte[] Key(int length, byte last)
    {
        var key = new byte[length];
        for (var index = 0; index < length; index++)
        {
            key[index] = (byte)(index % 251);
        }

        key[^1] = last;
        return key;
    }

    // The base has no order: compare the images as sets of byte strings.
    private static void AssertImages(byte[][] expected, List<byte[]> actual) =>
        Assert.Equal(
            expected.Select(Convert.ToHexString).Order(StringComparer.Ordinal),
            actual.Select(Convert.ToHexString).Order(StringComparer.Ordinal));
}
