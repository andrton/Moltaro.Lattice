using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.TestSupport.Indexes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search;

// A search by a set of values and one by a key of six fields find what the last write left, on a master that recovered
// from its journal and on a child that came back to its master. The answers come from the rows this test wrote.
public sealed class SearchAfterARecoveryTests
{
    [Fact]
    public async Task Master_that_recovered_finds_by_a_set_and_by_a_wide_key_what_the_last_write_left()
    {
        var provider = new ControlledProvider();
        List<Wide> held;

        await using (var master = await provider.OpenJournalOnlyAsync(WideSchema.Schema))
        {
            await WideSchema.InsertAsync(master, Rows());
            held = await ChangeAsync(master);
        }

        await using var recovered = await provider.OpenJournalOnlyAsync(null);

        Assert.True(provider.JournalEntriesRead > 0);
        ExpectFound(recovered, held);
    }

    [Fact]
    public async Task Child_that_came_back_finds_by_a_set_and_by_a_wide_key_the_state_of_the_position_it_is_at()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(WideSchema.Schema);
        await WideSchema.InsertAsync(master, Rows());
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await Returning.OpenChildAsync(link);

        ExpectFound(child, Rows());

        link.Cut(refusing: true);
        await Returning.AwayAsync(child, LatticeStatusReasonEnum.ConnectionLost);
        var held = await ChangeAsync(master);

        // Without its master the child stays where it was.
        ExpectFound(child, Rows());

        link.Refusing = false;
        await Returning.ResumedAsync(child, link);
        await child.WaitForPositionAsync(master.Position, Bound);

        ExpectFound(child, held);
    }

    // The rows of one value of B and of D: every combination of A, C, E and F.
    private static List<Wide> Rows() =>
        [.. WideSchema.Rows.Where(row => row is { B: "a", D: "b" }).Select(row => new Wide { Id = row.Id, A = row.A, B = row.B, C = row.C, D = row.D, E = row.E, F = row.F })];

    // Deletes every seventh row and gives every fifth a value 3 of A or of E, which none had.
    private static async Task<List<Wide>> ChangeAsync(EngineDatabase master)
    {
        var rows = Rows();
        var held = new List<Wide>();

        foreach (var (place, row) in rows.Index())
        {
            if (place % 7 == 0)
            {
                await master.Set<Wide>().DeleteAsync(row.Id);

                continue;
            }

            if (place % 5 == 0)
            {
                if (place % 2 == 0)
                {
                    row.A = 3;
                }
                else
                {
                    row.E = 3;
                }

                await master.Set<Wide>().ReplaceAsync(row);
            }

            held.Add(row);
        }

        return held;
    }

    // The value 1 of A and of E lies between those of the sets, which name them in no order and a null among them.
    private static void ExpectFound(ILatticeDatabase node, List<Wide> held)
    {
        Expect(node, IndexKey.In<int?>([3, null, 0, 2]), held.Where(row => row.A is null or 2 or 3));
        Expect(node, IndexKey.Equal<int?, string?, long?, string?>(2, "a", 1, "b").ThenIn<int?>([3, null, 2]),
            held.Where(row => row is { A: 2, C: 1, E: null or 2 or 3 }));
        Expect(node, IndexKey.In<int?>([3, null, 2]).ThenEqual("a").ThenEqual<long?>(null).ThenEqual("b").ThenEqual<int?>(null).ThenEqual<string?>(null),
            held.Where(row => row is { A: null or 2 or 3, C: null, E: null, F: null }));
        Expect(node, IndexKey.In<int?>([3, null, 0, 2]), held.Where(row => row.A is null or 2 or 3 && row.C is 1 or 2),
            ("ByFour", IndexKey.In<int?>([3, null, 2]).ThenEqual("a").Range(IndexBound.Inclusive(1L), null)), ("ByFive", IndexKey.All));
        Expect(node, IndexKey.All, held.Where(row => row is { A: 2, C: 1 }), ("ByFive", IndexKey.Equal<int?, string?, long?>(2, "a", 1)));

        foreach (var row in held.Where(row => row.C == 2))
        {
            Expect(node, WideSchema.Key(row.Values(), inEqual: 4), held.Where(other => other.Values().SequenceEqual(row.Values())));
        }
    }

    // In the order of BySix and in its reverse, a null after every value.
    private static void Expect(ILatticeDatabase node, IndexKey key, IEnumerable<Wide> matches, params (string Index, IndexKey Key)[] others)
    {
        string[] expected =
        [
            .. matches.OrderBy(row => row.A ?? int.MaxValue).ThenBy(row => row.C ?? long.MaxValue).ThenBy(row => row.E ?? int.MaxValue).ThenBy(row => row.F ?? "z", StringComparer.Ordinal).Select(Show),
        ];

        LatticeIndexCondition<Wide>[] conditions = [.. others.Select(other => node.Set<Wide>().Index(other.Index).Condition(other.Key))];

        Assert.NotEmpty(expected);
        Assert.Equal(expected, node.Set<Wide>().Index("BySix").Find(key, conditions).Select(Show));
        Assert.Equal(expected.Reverse(), node.Set<Wide>().Index("BySix").Find(key, new LatticeFindOptions { Reverse = true }, conditions).Items.Select(Show));
    }

    private static string Show(Wide row) => $"{row.Id}: {string.Join(", ", row.Values().Select(value => value ?? "null"))}";
}
