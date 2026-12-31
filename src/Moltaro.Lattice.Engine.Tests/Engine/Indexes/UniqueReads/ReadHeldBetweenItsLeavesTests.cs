using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Allocation;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads;

// What a read by a unique value costs the writes while it stands between its two leaves, or before it reads the first of them
// again: what any read held inside the protection costs them, and nothing after it has ended. The value is one nobody has and
// a separator of the tree, so each look goes over two leaves.
public sealed class ReadHeldBetweenItsLeavesTests(ITestOutputHelper output)
{
    private const int Large = 3 * 1024 * 1024;

    private const int Looks = 50;

    private static readonly ArenaOptions TwoSegments = new() { MemoryLimit = (2L * new ArenaOptions().SegmentSize) + (1024 * 1024) };

    // The offers of the switch in one look: between the leaves, at its end and before the first leaf is read again.
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Write_that_needs_memory_the_read_holds_waits_until_the_read_has_ended(int held)
    {
        await using var database = await EngineMaster.OpenAsync(UniqueSchema.Schema, new EngineTestInputs
        {
            Arena = TwoSegments,
            Allocator = new NativeAllocator(),
            DisableBackgroundMaintenance = true,
        });
        var value = await FillAsync(database);
        var accounts = database.Set<UniqueSchema.Account>();
        await accounts.InsertAsync(UniqueSchema.Of(1, "login", data: Large));
        using var hold = new HeldEngineCallback();
        var offers = 0;
        database.ArmReadSwitch(Offered);
        var reading = OwnThread.Run(() => OwnerRead.Of(database, "Get", value));
        await hold.ReachedAsync(reading);

        await OwnThread.Run(() => accounts.ReplaceAsync(UniqueSchema.Of(1, "login", "second", Large))).WaitAsync(Bound);
        Assert.True(database.Counters.Arena.RetiredBytes >= Large, "The read holds nothing.");
        var waits = RefusedWriteWait.Begins(database);
        var waiting = OwnThread.Run(() => accounts.ReplaceAsync(UniqueSchema.Of(1, "login", "third", Large)));
        await RefusedWriteWait.ExpectWaitingAsync(waits, waiting);
        Assert.False(hold.HasContinued);
        hold.Release();

        Assert.Null(await reading.WaitAsync(Bound));
        Assert.True((await waiting.WaitAsync(Bound)).Changed);
        Assert.Equal("third", accounts.Get(1L)?.Note);
        Assert.Equal(held, offers);
        database.DrainRetired();
        Assert.Equal(0, database.Counters.Arena.RetiredBytes);

        void Offered(RootHandle root)
        {
            if (++offers == held)
            {
                hold.Hold();
            }
            else if (offers == 1)
            {
                // Moves the position, so that the read reads its first leaf again.
                OwnThread.Run(() => database.Set<UniqueSchema.Numbered>().InsertAsync(NumberedNodes.Of(1_000, 100_000))).WaitAsync(Bound).GetAwaiter().GetResult();
            }

            if (offers < held)
            {
                database.ArmReadSwitch(Offered);
            }
        }
    }

    // All looks of a read are one stay inside the protection: what is retired since the first stays until the last.
    [Fact]
    public async Task Read_that_looks_again_keeps_what_was_retired_since_it_began_and_nothing_once_it_has_ended()
    {
        await using var nodes = await NumberedNodes.OpenAsync("master");
        var tree = await nodes.FillAsync();
        var value = tree.Leaves[1][0];
        await nodes.WriteAsync(batch => batch.Delete<UniqueSchema.Numbered, long>(value / 10));
        nodes.Reader.DrainRetired();
        var (offers, written) = (0, 0);
        var retired = new List<long>();
        nodes.Reader.ArmReadSwitch(Offered);

        Assert.Null(await nodes.ReadAsync("Get", value));

        output.WriteLine($"A read of {Looks + 1} looks, each beside a write into its first leaf, kept {retired[^1]} bytes, {(retired[^1] - retired[0]) / (Looks - 1)} a write.");
        Assert.Equal((Looks, (3 * Looks) + 2), (written, offers));
        Assert.True(retired.Zip(retired.Skip(1)).All(pair => pair.First < pair.Second), "A write retired nothing.");
        nodes.Reader.DrainRetired();
        Assert.Equal(0, nodes.Reader.Counters.Arena.RetiredBytes);

        void Offered(RootHandle root)
        {
            offers++;

            if (offers % 3 == 1 && written < Looks)
            {
                written++;
                nodes.WriteMeanwhile(batch => batch.Replace(NumberedNodes.Of((value / 10) - 1, value - 10 + (written % 9) + 1)));
                nodes.Reader.DrainRetired();
                retired.Add(nodes.Reader.Counters.Arena.RetiredBytes);
            }

            Assert.True(offers <= (3 * Looks) + 2, "The read goes on.");
            nodes.Reader.ArmReadSwitch(Offered);
        }
    }

    // Numbers in full leaves, of which the first of the second leaf then has nobody: that number.
    private static async Task<long> FillAsync(EngineDatabase database)
    {
        using var batch = database.CreateWriteBatch();

        for (var id = 1L; id <= 300; id++)
        {
            batch.Insert(NumberedNodes.Of(id, 10 * id));
        }

        await batch.CommitAsync();
        var value = IndexTree<long>.Of(database, "Numbered", "ByNumber").Leaves[1][0];
        await database.Set<UniqueSchema.Numbered>().DeleteAsync(value / 10);
        Assert.Contains(value, IndexTree<long>.Of(database, "Numbered", "ByNumber").Separators);

        return value;
    }
}
