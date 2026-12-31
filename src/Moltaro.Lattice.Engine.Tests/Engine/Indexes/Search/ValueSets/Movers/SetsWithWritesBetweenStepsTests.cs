using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Indexes;
using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Movers;

// Writes that move, delete, create and exchange the entities of SetsUnderWritersTests between two steps of a search by a set or
// with conditions, on one thread, so that the state each is returned in is known. Those within Find with options run in the code of the application that a search
// calls at each object it builds, which also fails now and then under a lazy search. No entity comes twice, each in its
// present state and in the order of the index, and none is missed that kept its place or moved ahead (MoverWalk).
// LATTICE_SET_SEEDS and LATTICE_SET_FIRST_SEED size a long run.
public sealed class SetsWithWritesBetweenStepsTests(ITestOutputHelper output)
{
    private const int Searches = 250;

    private static readonly int Seeds = LongRun.Number("LATTICE_SET_SEEDS", 3);

    private static readonly int FirstSeed = LongRun.Number("LATTICE_SET_FIRST_SEED", 1);

    [Fact]
    public Task Search_by_a_set_returns_what_kept_its_values_and_nothing_twice_whatever_is_written_between_its_steps() =>
        RunAsync(model => model.NextSearch());

    [Fact]
    public Task Search_with_conditions_returns_what_kept_its_place_and_matched_throughout_and_nothing_twice_whatever_is_written_between_its_steps() =>
        RunAsync(model => model.NextWithConditions());

    private async Task RunAsync(Func<MoverModel, MoverSearch> next)
    {
        var figures = new Figures();

        for (var seed = FirstSeed; seed < FirstSeed + Seeds; seed++)
        {
            await using var database = await EngineMaster.OpenAsync(MoverSchema.Schema);
            var random = new Random(seed);
            var model = new MoverModel(database, random);

            await OwnThread.Run(() =>
            {
                for (var write = 0; write < 60; write++)
                {
                    model.Write();
                }

                for (var number = 0; number < Searches; number++)
                {
                    var search = next(model);
                    var what = $"Seed {seed}, search {number}, {search}";

                    if (random.Next(2) == 0)
                    {
                        StepThrough(database, model, search, random, what, figures);
                    }
                    else
                    {
                        FindPage(database, model, search, random, what, figures);
                    }
                }
            }).WaitAsync(TestWait.Bound);
        }

        output.WriteLine($"{figures}");
        Assert.True(figures.Kept > Searches && figures.Failed > 0 && figures.More > 0, $"The searches met too little: {figures}.");
    }

    private static void StepThrough(EngineDatabase database, MoverModel model, MoverSearch search, Random random, string what, Figures figures)
    {
        var kept = model.Watch(search);
        using var steps = search.Find(database).GetEnumerator();
        var walk = new MoverWalk(search, reverse: false, skips: false, what);

        while (true)
        {
            (long Id, IReadOnlyDictionary<long, MoverState> States)? built = null;
            var fails = random.Next(6) == 0;
            bool moved;

            try
            {
                moved = Mover.Reading(mover =>
                {
                    built = (mover.Id, new Dictionary<long, MoverState>(model.States));
                    model.WriteWithin(mover, 2);

                    if (fails)
                    {
                        throw new InvalidOperationException("The code of the test failed.");
                    }
                }, steps.MoveNext);
            }
            catch (InvalidOperationException) when (fails && built is not null)
            {
                walk.Fail(built.Value.Id, built.Value.States);
                figures.Failed++;
                model.WriteSome(2);

                continue;
            }

            if (!moved)
            {
                break;
            }

            walk.Take(MoverState.Of(steps.Current), built!.Value.States);
            model.WriteSome(3);
        }

        walk.End(model.States.Values);
        Assert.False(steps.MoveNext(), $"{what}: a step after the end returned an entity.");
        ExpectNoneMissed(what, kept, walk.Returned, skipped: 0, figures);
    }

    private static void FindPage(EngineDatabase database, MoverModel model, MoverSearch search, Random random, string what, Figures figures)
    {
        var options = new LatticeFindOptions
        {
            Reverse = random.Next(2) == 0,
            Offset = random.Next(3) == 0 ? random.Next(1, 7) : 0,
            Limit = random.Next(2) == 0 ? random.Next(1, 9) : null,
        };
        var kept = model.Watch(search);
        var states = new List<IReadOnlyDictionary<long, MoverState>>();
        var found = Mover.Reading(mover =>
        {
            states.Add(new Dictionary<long, MoverState>(model.States));
            model.WriteWithin(mover, 3);
        }, () => search.Find(database, options));

        what = $"{what}, reverse {options.Reverse}, Offset {options.Offset}, Limit {options.Limit}";

        var walk = new MoverWalk(search, options.Reverse, skips: options.Offset > 0, what);

        foreach (var (place, mover) in found.Items.Index())
        {
            walk.Take(MoverState.Of(mover), states[place]);
        }

        // Nothing was written after the last entity was built, so the last step walked over what is there now.
        if (found.Items.Count == options.Limit)
        {
            walk.ExpectMore(found.HasMore, [.. model.States.Values]);
        }
        else
        {
            Assert.False(found.HasMore, $"{what}: HasMore after {found.Items.Count} entities.");
            walk.End(model.States.Values);
        }

        if (!found.HasMore)
        {
            ExpectNoneMissed(what, kept, walk.Returned, options.Offset, figures);
        }

        figures.More += found.HasMore ? 1 : 0;
    }

    private static void ExpectNoneMissed(string what, HashSet<long> kept, IReadOnlyList<MoverState> returned, int skipped, Figures figures)
    {
        var missed = kept.Except(returned.Select(state => state.Id)).ToList();

        Assert.True(missed.Count <= skipped, $"{what}: {string.Join(", ", missed)} kept their values and did not come, {skipped} skipped; {string.Join(", ", returned)} came.");
        figures.Kept += kept.Count;
        figures.Returned += returned.Count;
    }

    // What the searches met, so that a run that met nothing does not pass.
    private sealed class Figures
    {
        public int Kept { get; set; }

        public int Returned { get; set; }

        public int Failed { get; set; }

        public int More { get; set; }

        public override string ToString() => $"{Kept} entities kept their values, {Returned} came, {Failed} builds failed, {More} pages had more";
    }
}
