using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Batches;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.NumberedNodes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.Breaker;

// A read by a unique value answers as the read of its owner by primary key does when the database closes or faults between the
// steps of the read, at its root or between its two leaves, and in what a viewer does and is.
public sealed class OwnerReadsThatEndBetweenTheirStepsProbes
{
    private const long Elsewhere = 100_000;

    // The rounds of a reload, and beside them an entity type whose index has many leaves.
    private static readonly LatticeSchema MarkSchema = ReloadSchema.With("""
        {
          "Id": 3, "Name": "Mark",
          "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" }, { "Id": 2, "Name": "Number", "Type": "Int64" } ],
          "PrimaryKey": [1],
          "Indexes": [ { "Id": 1, "Name": "ByNumber", "Fields": [2], "Unique": true } ]
        }
        """);

    private static readonly string[] Views = ["by class", "by name"];

    private static readonly string[] States = ["open", "faulted", "closed"];

    private static readonly string[] Keys = ["present", "absent", "refused"];

    private static readonly string[] Viewers = ["reads", "throws", "is null", "is bound to a wrong field"];

    public static TheoryData<string, string, bool, int> Failures =>
        new MatrixTheoryData<string, string, bool, int>(NumberedNodes.Names, OwnerRead.Forms, [false, true],
            [(int)PublicationPointEnum.AfterNewEntries, (int)PublicationPointEnum.AfterFirstChange, (int)PublicationPointEnum.BeforePosition]);

    public static TheoryData<string, string, bool, bool> Closes => new MatrixTheoryData<string, string, bool, bool>(NumberedNodes.Names, OwnerRead.Forms, [false, true], [false, true]);

    public static TheoryData<string, string, string> Calls => new MatrixTheoryData<string, string, string>(States, Keys, Viewers);

    // The batch that gives the value to another entity stands at the place when the reads begin, and then fails there.
    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Read_beside_a_move_that_fails_answers_as_the_read_of_the_old_owner_by_key_does(string node, string form, bool atABorder, int place)
    {
        await using var nodes = await NumberedNodes.OpenAsync(node);
        var value = await FillAsync(nodes, atABorder);
        var point = (PublicationPointEnum)place;
        using var held = HeldPublication.Arm(nodes.Reader, point);
        var moving = Record.ExceptionAsync(() => OwnThread.Run(() => MoveAsync(nodes, value))).AsTask();
        await held.ReachedAsync();

        var byValue = await HeldRead.StartAtTheRootOrTheEndAsync(nodes.Reader, () => Told(() => OwnerRead.Of(nodes.Reader, form, value)));
        var byKey = await HeldRead.StartAtTheRootOrTheEndAsync(nodes.Reader, () => Told(() => IdByKey(nodes.Reader, form, value / 10)));

        // No store of an entity is made yet: nothing keeps the reads.
        if (point == PublicationPointEnum.AfterNewEntries)
        {
            await Task.WhenAll(byValue, byKey).WaitAsync(Bound);
        }

        Assert.False(held.HasContinued);
        held.Fail();

        var expected = point == PublicationPointEnum.AfterNewEntries ? $"{value / 10}" : "Unavailable";
        Assert.Equal((expected, expected), (await byValue.WaitAsync(Bound), await byKey.WaitAsync(Bound)));
        Assert.NotNull(await moving.WaitAsync(Bound));
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, nodes.Reader.State);
        Assert.Equal("Unavailable", Told(() => OwnerRead.Of(nodes.Reader, form, value)));
        Assert.Equal("Unavailable", Told(() => OwnerRead.Of(nodes.Reader, form, 5)));
    }

    // The read stands at its first switch while the batch comes to the place and fails there.
    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Read_inside_while_a_move_fails_answers_as_the_read_of_the_old_owner_by_key_does(string node, string form, bool atABorder, int place)
    {
        await using var nodes = await NumberedNodes.OpenAsync(node);
        var value = await FillAsync(nodes, atABorder);
        using var inside = new HeldEngineCallback();
        var (byValue, byKey) = await HoldBothAsync(nodes.Reader, form, value, atABorder, inside);

        using var held = HeldPublication.Arm(nodes.Reader, (PublicationPointEnum)place);
        var moving = Record.ExceptionAsync(() => OwnThread.Run(() => MoveAsync(nodes, value))).AsTask();
        await held.ReachedAsync();
        held.Fail();
        Assert.NotNull(await moving.WaitAsync(Bound));
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, nodes.Reader.State);
        inside.Release();

        var answers = (await byValue.WaitAsync(Bound), await byKey.WaitAsync(Bound));
        Assert.Equal(answers.Item2, answers.Item1);
        Assert.Contains(answers.Item1, new[] { $"{value / 10}", "Unavailable" });
    }

    // The close begins while the reads are inside and, half of the time, after the value has moved.
    [Theory]
    [MemberData(nameof(Closes))]
    public async Task Read_inside_while_the_node_closes_answers_as_the_read_of_an_owner_by_key_does(string node, string form, bool atABorder, bool hasMoved)
    {
        await using var nodes = await NumberedNodes.OpenAsync(node);
        var value = await FillAsync(nodes, atABorder);
        using var inside = new HeldEngineCallback();
        var (byValue, byKey) = await HoldBothAsync(nodes.Reader, form, value, atABorder, inside);

        if (hasMoved)
        {
            await OwnThread.Run(() => MoveAsync(nodes, value)).WaitAsync(Bound);
        }

        var closing = nodes.Reader.CloseAsync().AsTask();
        await Eventually.HoldsAsync(() => nodes.Reader.State != LatticeDatabaseStateEnum.Ready, () => $"The node is {nodes.Reader.State}.");
        inside.Release();

        var answers = (await byValue.WaitAsync(Bound), await byKey.WaitAsync(Bound));
        await closing.WaitAsync(Bound);

        // The entity had by key keeps its key when its number moves.
        Assert.Equal($"{value / 10}", answers.Item2);
        Assert.Equal(hasMoved ? "1" : $"{value / 10}", answers.Item1);
        Assert.Equal("ObjectDisposedException", Told(() => OwnerRead.Of(nodes.Reader, form, value)));
    }

    // The child loses more than its master keeps, among it the write that gives the value to another entity, and loads again
    // while the read stands between two leaves of the old load.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_between_two_leaves_of_a_load_that_ends_returns_the_owner_of_that_load(bool isView)
    {
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup { Schema = MarkSchema });
        await WriteMarksAsync(batch =>
        {
            for (var id = 1L; id <= 300; id++)
            {
                batch.Insert(MarkOf(id, 10 * id));
            }
        });
        await nodes.FollowsAsync();
        var value = IndexTree<long>.Of(nodes.Child, "Mark", "ByNumber").Leaves[1][0];
        var byNumber = nodes.Child.Set("Mark").Index("ByNumber");
        using var inside = new HeldEngineCallback();
        var reached = new TaskCompletionSource<RootHandle>(TaskCreationOptions.RunContinuationsAsynchronously);
        nodes.Child.ArmReadSwitch(root =>
        {
            reached.TrySetResult(root);
            inside.Hold();
        });
        var reading = ReadingThread.Run(ReadOwner);
        Assert.Equal(default, await reached.Task.WaitAsync(Bound));

        await nodes.LoseTooMuchAsync(back: false);
        await WriteMarksAsync(batch =>
        {
            batch.Replace(MarkOf(value / 10, Elsewhere));
            batch.Replace(MarkOf(1, value));
        });
        nodes.Link.Refusing = false;
        await nodes.StepAsync(ReloadStepEnum.Marked);
        Assert.False(reading.IsCompleted);
        inside.Release();

        Assert.Equal(value / 10, await reading.WaitAsync(Bound));
        await nodes.ReloadedAsync();
        Assert.Equal(1, await ReadingThread.Run(ReadOwner).WaitAsync(Bound));

        long? ReadOwner()
        {
            var key = IndexKey.Equal(value);

            if (isView)
            {
                return byNumber.TryView(key, static (LatticeRecordView view) => view["Id"].Get<long>(), out var id) ? id : null;
            }

            return byNumber.Get(key)?.Get<long>("Id");
        }

        LatticeRecord MarkOf(long id, long number) => new(nodes.Master.Set("Mark").EntityType) { ["Id"] = id, ["Number"] = number };

        async Task WriteMarksAsync(Action<ILatticeWriteBatch> members)
        {
            using var batch = nodes.Master.CreateWriteBatch();
            members(batch);
            await batch.CommitAsync().AsTask().WaitAsync(Bound);
        }
    }

    // Every call of a view by the value ends as the same call by the primary key.
    [Theory]
    [MemberData(nameof(Calls))]
    public async Task View_by_a_value_ends_as_the_view_by_key_does(string state, string key, string viewer)
    {
        await using var nodes = await NumberedNodes.OpenAsync("master");
        await nodes.WriteAsync(batch => batch.Insert(Of(1, 10)));

        if (state == "faulted")
        {
            using var held = HeldPublication.Arm(nodes.Reader, PublicationPointEnum.BeforePosition);
            var failing = Record.ExceptionAsync(() => OwnThread.Run(() => nodes.WriteAsync(batch => batch.Insert(Of(2, 20))))).AsTask();
            await held.ReachedAsync();
            held.Fail();
            Assert.NotNull(await failing.WaitAsync(Bound));
        }
        else if (state == "closed")
        {
            await nodes.Reader.CloseAsync().AsTask().WaitAsync(Bound);
        }

        foreach (var form in Views)
        {
            foreach (var hasState in new[] { false, true })
            {
                var byKey = Told(() => View(nodes.Reader, form, hasState, viewer, key, byValue: false));
                var byValue = Told(() => View(nodes.Reader, form, hasState, viewer, key, byValue: true));

                Assert.True(byKey == byValue, $"The view {form}{(hasState ? " with a state" : "")} of a key that is {key}, with a viewer that {viewer}, on a database that is {state}: by key {byKey}, by value {byValue}.");
            }
        }
    }

    // A viewer reads by the same value and by others, more deeply than one read at a time needs, while its entity is replaced.
    [Fact]
    public async Task Viewer_that_reads_by_unique_values_itself_sees_its_own_state_and_they_the_present()
    {
        await using var nodes = await NumberedNodes.OpenAsync("master");
        await nodes.WriteAsync(batch =>
        {
            batch.Insert(Of(1, 10));
            batch.Insert(Of(2, 20));
        });
        var index = nodes.Reader.Set<UniqueSchema.Numbered>().Index("ByNumber");

        var answer = await OwnThread.Run(() => ViewAndRead(8)).WaitAsync(Bound);

        Assert.Equal((10, 1L, 2L), answer);
        nodes.Reader.DrainRetired();
        Assert.Equal(0, nodes.Reader.DrainedCounters().Arena.RetiredBytes);

        // The number the outer view shows after everything, and the owners of the two numbers in the deepest one.
        (long Number, long? First, long? Second) ViewAndRead(int depth)
        {
            var found = index.TryView(IndexKey.Equal(10L), (NumberedView view) =>
            {
                var owner = view.Id;

                if (depth > 0)
                {
                    var (_, first, second) = ViewAndRead(depth - 1);
                    return (view.Number, first, second);
                }

                nodes.WriteMeanwhile(batch =>
                {
                    batch.Replace(Of(1, 20));
                    batch.Replace(Of(2, 10));
                });

                return (view.Number, index.Get(IndexKey.Equal(20L))?.Id, index.Get(IndexKey.Equal(10L))?.Id);
            }, out (long, long?, long?) result);
            Assert.True(found);

            return result;
        }
    }

    // Three hundred entities with ten times their ids; the value begins the second leaf or lies inside it.
    private static async Task<long> FillAsync(NumberedNodes nodes, bool atABorder)
    {
        var tree = await nodes.WriteAsync(batch =>
        {
            for (var id = 1L; id <= 300; id++)
            {
                batch.Insert(Of(id, 10 * id));
            }
        });

        return tree.Leaves[1][atABorder ? 0 : 5];
    }

    // The owner of the value gives it to entity 1, whose entry comes before every other.
    private static Task MoveAsync(NumberedNodes nodes, long value) => nodes.WriteAsync(batch =>
    {
        batch.Replace(Of(value / 10, Elsewhere));
        batch.Replace(Of(1, value));
    });

    // Both reads stand at their first switch: that of the value between its two leaves, or at its root.
    private static async Task<(Task<string> ByValue, Task<string> ByKey)> HoldBothAsync(EngineDatabase node, string form, long value, bool atABorder, HeldEngineCallback inside)
    {
        var byValue = await HoldAsync(() => OwnerRead.Of(node, form, value), isBetweenLeaves: atABorder);
        var byKey = await HoldAsync(() => IdByKey(node, form, value / 10), isBetweenLeaves: false);

        return (byValue, byKey);

        async Task<Task<string>> HoldAsync(Func<long?> read, bool isBetweenLeaves)
        {
            var reached = new TaskCompletionSource<RootHandle>(TaskCreationOptions.RunContinuationsAsynchronously);
            node.ArmReadSwitch(root =>
            {
                reached.TrySetResult(root);
                inside.Hold();
            });
            var reading = OwnThread.Run(() => Told(read));
            Assert.Equal(isBetweenLeaves, await reached.Task.WaitAsync(Bound) == default);

            return reading;
        }
    }

    private static long? IdByKey(EngineDatabase node, string form, long id) => form switch
    {
        "Get" => node.Set<UniqueSchema.Numbered>().Get(id)?.Id,
        "Get by name" => node.Set("Numbered").Get(id)?.Get<long>("Id"),
        "TryView" => node.Set<UniqueSchema.Numbered>().TryView(id, static (NumberedView view) => view.Id, out var viewed) ? viewed : null,
        _ => node.Set("Numbered").TryView(id, static view => view["Id"].Get<long>(), out var viewed) ? viewed : null,
    };

    private static long? View(EngineDatabase database, string form, bool hasState, string viewer, string key, bool byValue)
    {
        var typed = database.Set<UniqueSchema.Numbered>();
        var named = database.Set("Numbered");

        if (viewer == "is bound to a wrong field")
        {
            return ViewAs<MisboundView>(static _ => 1);
        }

        LatticeViewFunc<LatticeRecordView, long>? record = viewer == "is null" ? null : view => viewer == "throws" ? throw new InvalidTimeZoneException() : view["Id"].Get<long>();
        LatticeViewFunc<NumberedView, long>? numbered = viewer == "is null" ? null : view => viewer == "throws" ? throw new InvalidTimeZoneException() : view.Id;

        if (form == "by class")
        {
            return ViewAs(numbered);
        }

        LatticeViewFunc<LatticeRecordView, int, long>? recordWithState = record is null ? null : (view, _) => record(view);

        if (byValue)
        {
            var index = named.Index("ByNumber");

            return (hasState ? index.TryView(NumberKey(), 1, recordWithState!, out var result) : index.TryView(NumberKey(), record!, out result)) ? result : null;
        }

        return key == "refused"
            ? (hasState ? named.TryView("x", 1, recordWithState!, out var refused) : named.TryView("x", record!, out refused)) ? refused : null
            : (hasState ? named.TryView(Id(), 1, recordWithState!, out var found) : named.TryView(Id(), record!, out found)) ? found : null;

        long Id() => key == "present" ? 1L : 5L;

        IndexKey NumberKey() => key == "refused" ? IndexKey.Equal("x") : IndexKey.Equal(10 * Id());

        long? ViewAs<TView>(LatticeViewFunc<TView, long>? viewAs)
            where TView : ILatticeEntityView<TView, UniqueSchema.Numbered>, allows ref struct
        {
            LatticeViewFunc<TView, int, long>? withState = viewAs is null ? null : (view, _) => viewAs(view);

            if (byValue)
            {
                var index = typed.Index("ByNumber");

                return (hasState ? index.TryView(NumberKey(), 1, withState!, out var result) : index.TryView(NumberKey(), viewAs!, out result)) ? result : null;
            }

            return key == "refused"
                ? (hasState ? typed.TryView("x", 1, withState!, out var refused) : typed.TryView("x", viewAs!, out refused)) ? refused : null
                : (hasState ? typed.TryView(Id(), 1, withState!, out var found) : typed.TryView(Id(), viewAs!, out found)) ? found : null;
        }
    }

    // The entity found, "absent", or how the read failed.
    private static string Told(Func<long?> read)
    {
        try
        {
            return read()?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "absent";
        }
        catch (LatticeException failure)
        {
            return failure.Error.ToString();
        }
        catch (Exception failure) when (failure is ArgumentException or ObjectDisposedException or InvalidTimeZoneException)
        {
            return failure.GetType().Name;
        }
    }
}
