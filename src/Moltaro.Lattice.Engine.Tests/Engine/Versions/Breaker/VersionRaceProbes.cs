using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Versions.Breaker.VersionedSchema;
using static Moltaro.Lattice.Engine.Tests.Engine.Versions.Breaker.VersionForm;

namespace Moltaro.Lattice.Engine.Tests.Engine.Versions.Breaker;

// Probes of the breaker against "a replace on a versioned type compares the version on the master, in the same
// ordered write" (docs/work/epic-1/sprints/s33f.md, "Contract of part 5"): two edits of one entity from one
// version, one through a child and one on the master, as single writes and in batches, end with exactly one
// success; the loser fails with RevisionConflict, holds what it held and changed nothing; the child converges
// on what the master holds. The order is forced by a commit held in the persistence step of the master
// (HeldPersistence), or left to the threads for many rounds.
public sealed class VersionRaceProbes
{
    private const int Rounds = 100;

    [Theory]
    [MemberData(nameof(VersionForm.All), MemberType = typeof(VersionForm))]
    public async Task Replaces_from_one_version_racing_on_the_master_and_through_a_child_end_with_one_success_every_round(bool int64Version, bool byClass)
    {
        var form = new VersionForm(int64Version, byClass);
        await using var master = await OpenMasterAsync();
        await using var child = await OpenChildAsync(master);
        await Write(master, "insert", form.New(master, 1, "start"));

        for (var round = 0; round < Rounds; round++)
        {
            await child.WaitForPositionAsync(master.Position);
            var before = master.Position;
            var onTheMaster = form.Read(master, 1)!;
            var throughTheChild = form.Read(child, 1)!;
            var version = VersionOf(onTheMaster);
            Assert.Equal(version, VersionOf(throughTheChild));
            Rename(onTheMaster, $"master {round}");
            Rename(throughTheChild, $"child {round}");

            var fromTheChild = Task.Run(() => Write(child, "replace", throughTheChild));
            var fromTheMaster = Task.Run(() => Write(master, "replace", onTheMaster));
            var childOutcome = await OutcomeOf(fromTheChild);
            var masterOutcome = await OutcomeOf(fromTheMaster);

            Assert.True((childOutcome, masterOutcome) is (null, LatticeErrorEnum.RevisionConflict) or (LatticeErrorEnum.RevisionConflict, null),
                $"Round {round}: the child's replace ended with {childOutcome?.ToString() ?? "success"}, the master's with {masterOutcome?.ToString() ?? "success"}.");
            var (winner, loser) = childOutcome is null ? (throughTheChild, onTheMaster) : (onTheMaster, throughTheChild);
            var stored = form.Read(master, 1)!;
            Assert.Equal(NameOf(winner), NameOf(stored));
            Assert.Equal(VersionOf(stored), VersionOf(winner));
            Assert.Equal(version, VersionOf(loser));
            Assert.Equal(PositionAfter(before, 1), master.Position);
        }

        await ExpectConvergedAsync(master, child, form, 1);
    }

    [Theory]
    [MemberData(nameof(VersionForm.All), MemberType = typeof(VersionForm))]
    public async Task Replace_through_a_child_from_the_version_a_held_replace_on_the_master_checked_conflicts_once_that_one_commits(bool int64Version, bool byClass)
    {
        var form = new VersionForm(int64Version, byClass);
        var storage = new HeldPersistence(holding: false);
        await using var master = await OpenMasterAsync(storage);
        await using var child = await OpenChildAsync(master);
        await Write(master, "insert", form.New(master, 1, "start"));
        await child.WaitForPositionAsync(master.Position);
        var onTheMaster = form.Read(master, 1)!;
        var throughTheChild = form.Read(child, 1)!;
        var version = VersionOf(onTheMaster);
        Rename(onTheMaster, "master");
        Rename(throughTheChild, "child");

        try
        {
            storage.Hold();
            var first = Write(master, "replace", onTheMaster);
            await storage.NextAsync();

            var second = Write(child, "replace", throughTheChild);
            storage.ReleaseAll();

            Assert.Null(await OutcomeOf(first));
            Assert.Equal(LatticeErrorEnum.RevisionConflict, await OutcomeOf(second));
        }
        finally
        {
            storage.ReleaseAll();
        }

        Assert.Equal("master", NameOf(form.Read(master, 1)!));
        Assert.Equal(VersionOf(form.Read(master, 1)!), VersionOf(onTheMaster));
        Assert.Equal(version, VersionOf(throughTheChild));
        await ExpectConvergedAsync(master, child, form, 1);
    }

    [Theory]
    [MemberData(nameof(VersionForm.All), MemberType = typeof(VersionForm))]
    public async Task Replace_on_the_master_from_the_version_a_held_replace_through_a_child_checked_conflicts_once_that_one_commits(bool int64Version, bool byClass)
    {
        var form = new VersionForm(int64Version, byClass);
        var storage = new HeldPersistence(holding: false);
        await using var master = await OpenMasterAsync(storage);
        await using var child = await OpenChildAsync(master);
        await Write(master, "insert", form.New(master, 1, "start"));
        await child.WaitForPositionAsync(master.Position);
        var onTheMaster = form.Read(master, 1)!;
        var throughTheChild = form.Read(child, 1)!;
        var version = VersionOf(onTheMaster);
        Rename(onTheMaster, "master");
        Rename(throughTheChild, "child");

        try
        {
            storage.Hold();
            var first = Write(child, "replace", throughTheChild);
            await storage.NextAsync();

            var second = Write(master, "replace", onTheMaster);
            storage.ReleaseAll();

            Assert.Null(await OutcomeOf(first));
            Assert.Equal(LatticeErrorEnum.RevisionConflict, await OutcomeOf(second));
        }
        finally
        {
            storage.ReleaseAll();
        }

        Assert.Equal("child", NameOf(form.Read(master, 1)!));
        Assert.Equal(VersionOf(form.Read(master, 1)!), VersionOf(throughTheChild));
        Assert.Equal(version, VersionOf(onTheMaster));
        await ExpectConvergedAsync(master, child, form, 1);
    }

    // A batch through the child replaces 1 and 2 from their versions while a batch on the master that replaces 2
    // and 3 from the same versions is held in its commit: the child's batch is refused whole, 1 keeps its state,
    // and no member object of the refused batch changes.
    [Theory]
    [MemberData(nameof(VersionForm.All), MemberType = typeof(VersionForm))]
    public async Task Batch_through_a_child_that_shares_a_member_with_a_held_batch_on_the_master_is_refused_whole_and_its_objects_unchanged(bool int64Version, bool byClass)
    {
        var form = new VersionForm(int64Version, byClass);
        var storage = new HeldPersistence(holding: false);
        await using var master = await OpenMasterAsync(storage);
        await using var child = await OpenChildAsync(master);
        using (var inserts = master.CreateWriteBatch())
        {
            for (var number = 1; number <= 3; number++)
            {
                Add(inserts, "insert", form.New(master, number, "start"));
            }

            await inserts.CommitAsync();
        }

        await child.WaitForPositionAsync(master.Position);
        object[] childMembers = [form.Read(child, 1)!, form.Read(child, 2)!];
        object[] masterMembers = [form.Read(master, 2)!, form.Read(master, 3)!];
        var childVersions = childMembers.Select(VersionOf).ToArray();
        foreach (var member in childMembers)
        {
            Rename(member, "child");
        }

        foreach (var member in masterMembers)
        {
            Rename(member, "master");
        }

        using var masterBatch = master.CreateWriteBatch();
        using var childBatch = child.CreateWriteBatch();
        foreach (var member in masterMembers)
        {
            Add(masterBatch, "replace", member);
        }

        foreach (var member in childMembers)
        {
            Add(childBatch, "replace", member);
        }

        try
        {
            storage.Hold();
            var first = masterBatch.CommitAsync().AsTask();
            await storage.NextAsync();

            var second = childBatch.CommitAsync().AsTask();
            storage.ReleaseAll();

            Assert.Null(await OutcomeOf(first));
            Assert.Equal(LatticeErrorEnum.RevisionConflict, await OutcomeOf(second));
        }
        finally
        {
            storage.ReleaseAll();
        }

        Assert.Equal("start", NameOf(form.Read(master, 1)!));
        Assert.Equal(childVersions, childMembers.Select(VersionOf).ToArray());
        Assert.Equal(VersionOf(form.Read(master, 2)!), VersionOf(masterMembers[0]));
        Assert.Equal(VersionOf(form.Read(master, 3)!), VersionOf(masterMembers[1]));
        await ExpectConvergedAsync(master, child, form, 1, 2, 3);
    }

    // A replace and a delete given the object, from one version, race on the two nodes: exactly one succeeds.
    [Theory]
    [MemberData(nameof(VersionForm.All), MemberType = typeof(VersionForm))]
    public async Task Replace_and_delete_by_object_from_one_version_racing_on_the_two_nodes_end_with_one_success_every_round(bool int64Version, bool byClass)
    {
        var form = new VersionForm(int64Version, byClass);
        await using var master = await OpenMasterAsync();
        await using var child = await OpenChildAsync(master);

        for (var round = 0; round < Rounds / 2; round++)
        {
            if (form.Read(master, 1) is null)
            {
                await Write(master, "insert", form.New(master, 1, "start"));
            }

            await child.WaitForPositionAsync(master.Position);
            var before = master.Position;
            var deleteOnTheChild = round % 2 == 0;
            var replaced = form.Read(deleteOnTheChild ? master : child, 1)!;
            var deleted = form.Read(deleteOnTheChild ? child : master, 1)!;
            var version = VersionOf(replaced);
            Rename(replaced, $"replaced {round}");

            var replace = Task.Run(() => Write(deleteOnTheChild ? master : child, "replace", replaced));
            var delete = Task.Run(() => Write(deleteOnTheChild ? child : master, "delete", deleted));
            var replaceOutcome = await OutcomeOf(replace);
            var deleteOutcome = await OutcomeOf(delete);

            Assert.True((replaceOutcome, deleteOutcome) is (null, LatticeErrorEnum.RevisionConflict) or (LatticeErrorEnum.RevisionConflict, null),
                $"Round {round}: the replace ended with {replaceOutcome?.ToString() ?? "success"}, the delete with {deleteOutcome?.ToString() ?? "success"}.");
            Assert.Equal(PositionAfter(before, 1), master.Position);
            if (replaceOutcome is null)
            {
                Assert.Equal(VersionOf(form.Read(master, 1)!), VersionOf(replaced));
            }
            else
            {
                Assert.Null(form.Read(master, 1));
                Assert.Equal(version, VersionOf(replaced));
            }

            Assert.Equal(version, VersionOf(deleted));
        }

        await ExpectConvergedAsync(master, child, form, 1);
    }

    // Two children replace from the version each read, in many rounds: exactly one succeeds, and both children
    // converge on what the master holds.
    [Theory]
    [MemberData(nameof(VersionForm.All), MemberType = typeof(VersionForm))]
    public async Task Replaces_from_one_version_racing_through_two_children_end_with_one_success_every_round(bool int64Version, bool byClass)
    {
        var form = new VersionForm(int64Version, byClass);
        await using var master = await OpenMasterAsync();
        await using var first = await OpenChildAsync(master);
        await using var second = await OpenChildAsync(master);
        await Write(master, "insert", form.New(master, 1, "start"));

        for (var round = 0; round < Rounds / 2; round++)
        {
            await first.WaitForPositionAsync(master.Position);
            await second.WaitForPositionAsync(master.Position);
            var before = master.Position;
            var one = form.Read(first, 1)!;
            var other = form.Read(second, 1)!;
            var version = VersionOf(one);
            Rename(one, $"first {round}");
            Rename(other, $"second {round}");

            var fromOne = Task.Run(() => Write(first, "replace", one));
            var fromOther = Task.Run(() => Write(second, "replace", other));
            var oneOutcome = await OutcomeOf(fromOne);
            var otherOutcome = await OutcomeOf(fromOther);

            Assert.True((oneOutcome, otherOutcome) is (null, LatticeErrorEnum.RevisionConflict) or (LatticeErrorEnum.RevisionConflict, null),
                $"Round {round}: {oneOutcome?.ToString() ?? "success"} and {otherOutcome?.ToString() ?? "success"}.");
            var (winner, loser) = oneOutcome is null ? (one, other) : (other, one);
            Assert.Equal(VersionOf(form.Read(master, 1)!), VersionOf(winner));
            Assert.Equal(version, VersionOf(loser));
            Assert.Equal(PositionAfter(before, 1), master.Position);
        }

        await ExpectConvergedAsync(master, first, form, 1);
        await ExpectConvergedAsync(master, second, form, 1);
    }

    // A partial update given the revision TryGet reports and a replace given the version of the same read race on
    // the two nodes: they check the same state, and exactly one succeeds.
    [Theory]
    [MemberData(nameof(VersionForm.All), MemberType = typeof(VersionForm))]
    public async Task Partial_update_from_a_revision_and_replace_from_the_version_of_one_read_end_with_one_success_every_round(bool int64Version, bool byClass)
    {
        var form = new VersionForm(int64Version, byClass);
        await using var master = await OpenMasterAsync();
        await using var child = await OpenChildAsync(master);
        await Write(master, "insert", form.New(master, 1, "start"));

        for (var round = 0; round < Rounds / 2; round++)
        {
            await child.WaitForPositionAsync(master.Position);
            var before = master.Position;
            var updateOnTheChild = round % 2 == 0;
            var updater = updateOnTheChild ? child : master;
            var replacer = updateOnTheChild ? master : child;
            var records = updater.Set(form.EntityType);
            Assert.True(form.Int64Version ? records.TryGet(1L, out _, out var revision) : records.TryGet("m1", out _, out revision));
            var replaced = form.Read(replacer, 1)!;
            var version = VersionOf(replaced);
            Rename(replaced, $"replaced {round}");
            var update = form.Int64Version ? records.CreateUpdate(1L) : records.CreateUpdate("m1");
            update.Assign("Name", $"updated {round}");

            var updating = Task.Run(() => update.CommitAsync(revision).AsTask());
            var replacing = Task.Run(() => Write(replacer, "replace", replaced));
            var updateOutcome = await OutcomeOf(updating);
            var replaceOutcome = await OutcomeOf(replacing);

            Assert.True((updateOutcome, replaceOutcome) is (null, LatticeErrorEnum.RevisionConflict) or (LatticeErrorEnum.RevisionConflict, null),
                $"Round {round}: the update ended with {updateOutcome?.ToString() ?? "success"}, the replace with {replaceOutcome?.ToString() ?? "success"}.");
            Assert.Equal(PositionAfter(before, 1), master.Position);
            Assert.Equal(replaceOutcome is null ? VersionOf(form.Read(master, 1)!) : version, VersionOf(replaced));
        }

        await ExpectConvergedAsync(master, child, form, 1);
    }

    private static LatticePosition PositionAfter(LatticePosition position, int writes) =>
        new(position.History, position.Leadership, position.Sequence + (ulong)writes);

    private static async Task ExpectConvergedAsync(EngineDatabase master, EngineDatabase child, VersionForm form, params int[] numbers)
    {
        await child.WaitForPositionAsync(master.Position);
        foreach (var number in numbers)
        {
            var onTheMaster = form.Read(master, number);
            var onTheChild = form.Read(child, number);
            Assert.Equal(onTheMaster is null, onTheChild is null);
            if (onTheMaster is not null)
            {
                Assert.Equal(NameOf(onTheMaster), NameOf(onTheChild!));
                Assert.Equal(VersionOf(onTheMaster), VersionOf(onTheChild!));
            }
        }
    }
}
