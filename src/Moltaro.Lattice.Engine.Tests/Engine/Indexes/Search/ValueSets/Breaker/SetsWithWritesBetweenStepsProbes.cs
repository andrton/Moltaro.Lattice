using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Breaker;

// Writes that move, delete, create and exchange entities between two steps of a search by a set, on one thread, so that the
// state each entity is returned in is known. Those within Find with options run in the code of the application that a search
// calls at each object it builds, which also fails now and then under a lazy search. No entity comes twice, each in its
// present state and in the order of the index, and every one that kept its indexed values from the first step to the last.
// LATTICE_SET_SEEDS and LATTICE_SET_FIRST_SEED size a long run.
public sealed class SetsWithWritesBetweenStepsProbes(ITestOutputHelper output)
{
    private const int Searches = 250;

    private static readonly int Seeds = LongRun.Number("LATTICE_SET_SEEDS", 3);

    private static readonly int FirstSeed = LongRun.Number("LATTICE_SET_FIRST_SEED", 1);

    [Fact]
    public async Task Search_by_a_set_returns_what_kept_its_values_and_nothing_twice_whatever_is_written_between_its_steps()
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
                    var search = model.NextSearch();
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
        using var steps = database.Set<Mover>().Index(search.Index).Find(search.Key()).GetEnumerator();
        var returned = new List<MoverState>();

        while (true)
        {
            IReadOnlyDictionary<long, MoverState>? atBuild = null;
            var fails = random.Next(6) == 0;
            bool moved;

            try
            {
                moved = Mover.Reading(() =>
                {
                    atBuild = new Dictionary<long, MoverState>(model.States);
                    model.WriteSome(2);

                    if (fails)
                    {
                        throw new InvalidOperationException("The code of the probe failed.");
                    }
                }, steps.MoveNext);
            }
            catch (InvalidOperationException) when (fails && atBuild is not null)
            {
                figures.Failed++;
                model.WriteSome(2);

                continue;
            }

            if (!moved)
            {
                break;
            }

            Take(search, returned, MoverState.Of(steps.Current), atBuild!, reverse: false, what);
            model.WriteSome(3);
        }

        Assert.False(steps.MoveNext(), $"{what}: a step after the end returned an entity.");
        ExpectNoneMissed(what, kept, returned, skipped: 0, figures);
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
        var found = Mover.Reading(() =>
        {
            states.Add(new Dictionary<long, MoverState>(model.States));
            model.WriteSome(3);
        }, () => database.Set<Mover>().Index(search.Index).Find(search.Key(), options));
        var returned = new List<MoverState>();

        what = $"{what}, reverse {options.Reverse}, Offset {options.Offset}, Limit {options.Limit}";

        foreach (var (place, mover) in found.Items.Index())
        {
            Take(search, returned, MoverState.Of(mover), states[place], options.Reverse, what);
        }

        if (!found.HasMore)
        {
            ExpectNoneMissed(what, kept, returned, options.Offset, figures);
        }

        if (options.Limit is not { } limit || options.Offset > 0)
        {
            return;
        }

        // Nothing was written after the last entity was built, so what the look for one more found is there now.
        var last = returned.Count == limit ? returned[^1] : null;
        var ahead = last is null
            ? []
            : model.States.Values.Where(state => search.Matches(state) && returned.All(other => other.Id != state.Id) && Order(last, state) <= 0).ToList();

        Assert.True(!found.HasMore || ahead.Count > 0, $"{what}: HasMore, and nothing follows {last}.");
        figures.More += found.HasMore ? 1 : 0;

        int Order(MoverState left, MoverState right) => options.Reverse ? search.Compare(right, left) : search.Compare(left, right);
    }

    private static void Take(MoverSearch search, List<MoverState> returned, MoverState state, IReadOnlyDictionary<long, MoverState> atBuild, bool reverse, string what)
    {
        Assert.True(returned.All(other => other.Id != state.Id), $"{what}: {state} came twice, after {string.Join(", ", returned)}.");
        Assert.True(atBuild.TryGetValue(state.Id, out var present) && present == state, $"{what}: {state} came, and it was {present?.ToString() ?? "deleted"}.");
        Assert.True(search.Matches(state), $"{what}: {state} does not match.");

        if (returned.Count > 0)
        {
            var order = search.Compare(returned[^1], state);
            Assert.True(reverse ? order >= 0 : order <= 0, $"{what}: {state} came after {returned[^1]}.");
        }

        returned.Add(state);
    }

    private static void ExpectNoneMissed(string what, HashSet<long> kept, List<MoverState> returned, int skipped, Figures figures)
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
