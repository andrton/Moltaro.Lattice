using System.Diagnostics;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Lanes;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.Relays.RelaySchema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.Relays;

// Reads of a value nobody has, whose separator still stands, so that each look reads two leaves, beside a writer that never
// pauses (docs/design/ordered-index.md, "The read by the full key of a unique index"). LATTICE_ENDS_WRITES sizes a long run.
public sealed class ReadsBesideAWriterThatNeverPausesTests(ITestOutputHelper output)
{
    // The offers of the switch in one look: between the two leaves, at its end and before the first leaf is read again.
    private const int OffersOfALook = 3;

    private static readonly int Writes = LongRun.Number("LATTICE_ENDS_WRITES", 1_000);

    // The number is the length of the text the value is, or 0 for a number.
    public static TheoryData<string, int> Reads => new MatrixTheoryData<string, int>(["master", "child"], [0, 8_000]);

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task Read_takes_one_look_beside_writes_of_another_entity_type(string node, int length)
    {
        var mostOffers = await MeasureAsync(node, length, RelayMoveEnum.Unrelated);

        Assert.True(mostOffers <= OffersOfALook, $"A read looked again: it offered the switch {mostOffers} times.");
    }

    // The writes that make a read look again, one after another. How many looks one takes is told and not asserted: there is
    // no fixed number. The run is over only when every read has ended.
    [Theory]
    [MemberData(nameof(Reads))]
    public async Task Read_ends_beside_writes_into_the_first_of_its_two_leaves(string node, int length)
    {
        var mostOffers = await MeasureAsync(node, length, RelayMoveEnum.ShiftNeighbour);

        Assert.True(mostOffers >= OffersOfALook - 1, "No read was measured.");
    }

    // The most offers of the switch in one read.
    private async Task<int> MeasureAsync(string node, int length, RelayMoveEnum move)
    {
        await using var course = await RelayCourse.OpenAsync(node == "child", Math.Max(length, 20));
        var index = length == 0 ? RelayCourse.BySlot : RelayCourse.ByLabel;
        var slot = course.Slots(index, 1).AtBorders[0];
        var writer = new RelayWriter(course, [slot], [move], Writes, seed: 1);
        await writer.LeaveAllAsync();
        await course.FollowAsync();
        course.ExpectBorder(index, slot);

        var reader = course.Child ?? course.Master;
        var byValue = reader.Set<Relay>().Index(index);
        var key = course.KeyOf(index, slot);
        var (reads, offers, mostOffers, longest) = (0L, 0, 0, TimeSpan.Zero);

        await ReadersAndWriter.RunAsync(1, _ => Read, async () =>
        {
            await writer.WriteAsync();
            await course.FollowAsync();
        });

        output.WriteLine($"{move}, {(length == 0 ? "a number" : $"a text of {length}")}, on the {node}: {reads} reads beside {Writes} writes. "
            + $"The most looks of a read were {(mostOffers + OffersOfALook - 1) / OffersOfALook}, and the longest read took {longest.TotalMicroseconds:F0} microseconds.");

        return mostOffers;

        void Read()
        {
            offers = 0;
            reader.ArmReadSwitch(Offered);
            var started = Stopwatch.GetTimestamp();
            Assert.False(byValue.TryGet(key, out _));
            longest = TimeSpan.FromTicks(Math.Max(longest.Ticks, Stopwatch.GetElapsedTime(started).Ticks));
            mostOffers = Math.Max(mostOffers, offers);
            reads++;
        }

        void Offered(RootHandle root)
        {
            Assert.Equal(default, root);
            offers++;
            reader.ArmReadSwitch(Offered);
        }
    }
}
