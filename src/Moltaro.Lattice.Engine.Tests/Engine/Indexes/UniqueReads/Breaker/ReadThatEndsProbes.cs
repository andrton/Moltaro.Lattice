using Moltaro.Lattice.Access;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Lanes;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.Breaker.RelaySchema;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.Breaker;

// A read by a unique value ends while a writer never pauses, for a value that has an owner and for one that has none. The value
// is the first of a leaf, so that a look for it reads two leaves unless its owner lies in the first. LATTICE_ENDS_WRITES sizes
// a long run.
public sealed class ReadThatEndsProbes(ITestOutputHelper output)
{
    private static readonly int Writes = LongRun.Number("LATTICE_ENDS_WRITES", 3_000);

    public static TheoryData<string, int, bool> Values => new MatrixTheoryData<string, int, bool>(["master", "child"], [0, 20, 300, 2_000, 8_000], [false, true]);

    // With no label the value is a number. The writes change another entity type while nobody has the value, or hand the value on.
    [Theory]
    [MemberData(nameof(Values))]
    public async Task Read_ends_long_before_a_writer_that_never_pauses(string node, int labelLength, bool isHandedOn)
    {
        // A search, which takes one look a step, beside the same writes.
        var search = await MeasureAsync(static (index, key) => index.Find(key).FirstOrDefault() is not null);
        var read = await MeasureAsync(static (index, key) => index.TryGet(key, out _));

        var value = labelLength == 0 ? "a number" : $"a text of {labelLength}";
        var course = isHandedOn ? "every write hands on" : "nobody has, beside writes of another type";
        var message = $"By {value} that {course}, on the {node}: {read.Reads} reads ended beside {Writes} writes, and the longest saw {read.Longest} publications; "
            + $"{read.RetiredBytes} bytes were retired at the end. Of {search.Reads} searches the longest saw {search.Longest}, with {search.RetiredBytes} bytes.";
        output.WriteLine(message);
        Assert.True(read.Longest < Writes / 2, message);

        async Task<(long Reads, long Longest, long RetiredBytes)> MeasureAsync(Func<ILatticeIndex<Relay>, IndexKey, bool> look)
        {
            await using var course = await RelayCourse.OpenAsync(node == "child", Math.Max(labelLength, 20));
            var index = labelLength == 0 ? RelayCourse.BySlot : RelayCourse.ByLabel;
            var slot = course.Slots(index, 1).AtBorders[0];
            course.ExpectBorder(index, slot);
            var writer = new RelayWriter(course, [slot], [isHandedOn ? RelayMoveEnum.PassByReplacements : RelayMoveEnum.Unrelated], Writes, seed: 1);

            if (!isHandedOn)
            {
                await writer.LeaveAllAsync();
                await course.FollowAsync();
                course.ExpectBorder(index, slot);
            }

            var reader = course.Child ?? course.Master;
            var byValue = reader.Set<Relay>().Index(index);
            var key = course.KeyOf(index, slot, other: labelLength > 0);
            var (reads, longest, retiredBytes) = (0L, 0L, 0L);

            await ReadersAndWriter.RunAsync(1, _ => Read, async () =>
            {
                await writer.WriteAsync();
                await course.FollowAsync();
                retiredBytes = reader.Counters.Arena.RetiredBytes;
            });

            return (reads, longest, retiredBytes);

            void Read()
            {
                var before = reader.Position.Sequence;
                look(byValue, key);
                longest = Math.Max(longest, (long)(reader.Position.Sequence - before));
                reads++;
            }
        }
    }

    // A publication of any other entity falls into each look. A value nobody has costs one look, whether its entries lay in one
    // leaf or on both sides of a separator.
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    public async Task Look_for_a_value_nobody_has_is_not_made_again_beside_writes_of_another_type(bool atABorder, int looks)
    {
        const int Published = 20;
        await using var course = await RelayCourse.OpenAsync(withChild: false, labelLength: 20);
        var (borders, within) = course.Slots(RelayCourse.BySlot, 1);
        var slot = atABorder ? borders[0] : within;
        var writer = new RelayWriter(course, [slot], [RelayMoveEnum.Unrelated], Published + 1, seed: 1);
        await writer.LeaveAllAsync();
        var (made, published) = (0, 0);
        course.Master.ArmReadSwitch(Publish);

        var found = await OwnThread.Run(() => course.Master.Set<Relay>().Index(RelayCourse.BySlot).TryGet(IndexKey.Equal(slot), out _)).WaitAsync(Bound);

        Assert.False(found);
        Assert.Equal(looks, made);

        // At the end of a look, and where it reads two leaves also between them and before the first of them is read again.
        void Publish(RootHandle root)
        {
            Assert.Equal(default, root);
            made++;

            if (published++ < Published)
            {
                OwnThread.Run(() => course.Master.Set<Noise>().UpsertAsync(new Noise { Id = 1, Turn = published })).WaitAsync(Bound).GetAwaiter().GetResult();
            }

            if (atABorder)
            {
                course.Master.ArmReadSwitch(_ => course.Master.ArmReadSwitch(_ => course.Master.ArmReadSwitch(Publish)));
            }
        }
    }
}
