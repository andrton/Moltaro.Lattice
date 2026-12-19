using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Versions.Breaker.VersionedSchema;
using static Moltaro.Lattice.Engine.Tests.Engine.Versions.Breaker.VersionForm;

namespace Moltaro.Lattice.Engine.Tests.Engine.Versions.Breaker;

// Probes of the breaker against the write-back of versions (docs/work/epic-1/sprints/s33f.md, "Contract of
// part 5", "Write-back"): the object of a write holds its new version once the write succeeded, a member of a
// batch once CommitAsync succeeded, never before, and never after a failure; the version written back is the
// one every later read returns, on the master, on a child and after a reopen of a durable master, so that a
// replace from it succeeds. A batch whose members include ones that change nothing numbers its members by their
// places among all of them.
public sealed class WriteBackProbes
{
    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    public async Task Members_of_a_batch_hold_their_old_versions_while_its_commit_is_held_and_their_new_ones_once_it_succeeds(bool int64Version, bool byClass, bool throughAChild)
    {
        var form = new VersionForm(int64Version, byClass);
        var storage = new HeldPersistence(holding: false);
        await using var master = await OpenMasterAsync(storage);
        await using var child = await OpenChildAsync(master);
        var sender = throughAChild ? child : master;
        await Write(master, "insert", form.New(master, 2, "two"));
        await Write(master, "insert", form.New(master, 3, "three"));
        await sender.WaitForPositionAsync(master.Position);
        object[] members = [form.New(sender, 1, "one"), form.Read(sender, 2)!, form.Read(sender, 3)!];
        var before = members.Select(VersionOf).ToArray();
        using var batch = sender.CreateWriteBatch();
        Add(batch, "insert", members[0]);
        Add(batch, "replace", members[1]);
        Add(batch, "upsert", members[2]);

        try
        {
            storage.Hold();
            var commit = batch.CommitAsync().AsTask();
            await storage.NextAsync();
            Assert.Equal(before, members.Select(VersionOf).ToArray());
            Assert.False(commit.IsCompleted);
            Assert.Equal(before, members.Select(VersionOf).ToArray());

            storage.ReleaseAll();
            await commit.WaitAsync(TestWait.Bound);
        }
        finally
        {
            storage.ReleaseAll();
        }

        await child.WaitForPositionAsync(master.Position);
        for (var place = 0; place < members.Length; place++)
        {
            Assert.Equal(VersionOf(form.Read(master, place + 1)!), VersionOf(members[place]));
            Assert.Equal(VersionOf(form.Read(child, place + 1)!), VersionOf(members[place]));
        }
    }

    [Theory]
    [MemberData(nameof(VersionForm.All), MemberType = typeof(VersionForm))]
    public async Task Object_of_a_write_through_a_child_that_has_not_applied_it_holds_its_old_version_until_the_write_returns(bool int64Version, bool byClass)
    {
        var form = new VersionForm(int64Version, byClass);
        await using var master = await OpenMasterAsync();
        await using var child = await OpenChildAsync(master);
        await Write(master, "insert", form.New(master, 1, "start"));
        await child.WaitForPositionAsync(master.Position);
        var replaced = form.Read(child, 1)!;
        var version = VersionOf(replaced);
        Rename(replaced, "replaced");
        var before = master.Position;

        Task<LatticeWriteResult> write;
        using (child.SuspendApplying())
        {
            write = Write(child, "replace", replaced);
            await Eventually.HoldsAsync(() => master.Position != before, "The master did not commit the replace.");
            Assert.Equal(version, VersionOf(replaced));
            Assert.False(write.IsCompleted);
        }

        await write.WaitAsync(TestWait.Bound);
        Assert.Equal(VersionOf(form.Read(child, 1)!), VersionOf(replaced));
    }

    // Refusals of a batch: a stale replace, a missing entity to replace, an insert of a key that exists. Each
    // refuses the whole batch, and no member object changes, the valid ones included.
    [Theory]
    [InlineData(true, true, "stale")]
    [InlineData(false, false, "stale")]
    [InlineData(true, false, "missing")]
    [InlineData(false, true, "missing")]
    [InlineData(true, true, "taken")]
    [InlineData(false, false, "taken")]
    public async Task Batch_refused_through_a_child_leaves_every_member_object_as_it_was(bool int64Version, bool byClass, string refusal)
    {
        var form = new VersionForm(int64Version, byClass);
        await using var master = await OpenMasterAsync();
        await using var child = await OpenChildAsync(master);
        await Write(master, "insert", form.New(master, 2, "two"));
        await Write(master, "insert", form.New(master, 3, "three"));
        await child.WaitForPositionAsync(master.Position);
        var replaced = form.Read(child, 2)!;
        var failing = refusal switch
        {
            "stale" => form.Read(child, 3)!,
            "missing" => form.Copy(child, form.Read(child, 3)!, 4),
            _ => form.New(child, 3, "taken"),
        };
        if (refusal is "stale")
        {
            await Write(master, "replace", form.Read(master, 3)!);
        }

        object[] members = [form.New(child, 1, "one"), replaced, form.New(child, 5, "five"), failing];
        var before = members.Select(VersionOf).ToArray();
        var position = master.Position;
        using var batch = child.CreateWriteBatch();
        Add(batch, "insert", members[0]);
        Add(batch, "replace", members[1]);
        Add(batch, "upsert", members[2]);
        Add(batch, refusal is "taken" ? "insert" : "replace", members[3]);

        var outcome = await OutcomeOf(batch.CommitAsync().AsTask());

        Assert.Equal(refusal is "taken" ? LatticeErrorEnum.DuplicateKey : LatticeErrorEnum.RevisionConflict, outcome);
        Assert.Equal(before, members.Select(VersionOf).ToArray());
        Assert.Equal(position, master.Position);
        Assert.Null(form.Read(master, 1));
    }

    // A commit the store rolls back definitely: the write fails and its objects keep what they held.
    [Theory]
    [MemberData(nameof(VersionForm.All), MemberType = typeof(VersionForm))]
    public async Task Single_write_and_batch_whose_durable_commit_is_rolled_back_leave_their_objects_as_they_were(bool int64Version, bool byClass)
    {
        var form = new VersionForm(int64Version, byClass);
        var provider = new ControlledProvider();
        await using var master = await OpenDurableMasterAsync(provider);
        await Write(master, "insert", form.New(master, 2, "two"));
        var replaced = form.Read(master, 2)!;
        var version = VersionOf(replaced);
        Rename(replaced, "replaced");
        var inserted = form.New(master, 1, "one");
        var insertedVersion = VersionOf(inserted);
        using var batch = master.CreateWriteBatch();
        Add(batch, "insert", inserted);
        Add(batch, "replace", form.Copy(master, replaced, 2));

        provider.Committing = _ => throw new LatticeException(LatticeErrorEnum.Unavailable, "Rolled back.");
        var single = await OutcomeOf(Write(master, "replace", replaced));
        var batched = await OutcomeOf(batch.CommitAsync().AsTask());
        provider.Committing = null;

        Assert.NotNull(single);
        Assert.NotNull(batched);
        Assert.Equal(version, VersionOf(replaced));
        Assert.Equal(insertedVersion, VersionOf(inserted));
    }

    // A batch whose members include a delete of an absent key and a partial update that changes nothing numbers
    // its members by their places among all of them; the versions written back are those the master, a child that
    // followed, a child that loaded, and a durable master reopened from its journal and from its base each read,
    // and a replace from each succeeds after the reopen.
    [Theory]
    [MemberData(nameof(VersionForm.All), MemberType = typeof(VersionForm))]
    public async Task Versions_written_back_from_a_batch_with_members_that_change_nothing_are_what_every_later_read_returns(bool int64Version, bool byClass)
    {
        var form = new VersionForm(int64Version, byClass);
        var provider = new ControlledProvider();
        object[] members;
        await using (var master = await OpenDurableMasterAsync(provider))
        {
            await using var follower = await OpenChildAsync(master);
            await Write(master, "insert", form.New(master, 2, "two"));
            await Write(master, "insert", form.New(master, 3, "three"));
            members = [form.New(master, 1, "one"), form.Read(master, 2)!, form.New(master, 4, "four")];
            Rename(members[1], "two again");
            var unchanged = master.Set(form.EntityType).CreateUpdate(form.Int64Version ? 3L : (object)"m3");
            unchanged.Assign("Name", "three");

            using var batch = master.CreateWriteBatch();
            if (form.Int64Version)
            {
                batch.Delete<Account, long>(9L);
            }
            else
            {
                batch.Delete<Member, string>("m9");
            }

            Add(batch, "insert", members[0]);
            batch.Update(unchanged);
            Add(batch, "replace", members[1]);
            Add(batch, "upsert", members[2]);
            await batch.CommitAsync();

            await follower.WaitForPositionAsync(master.Position);
            await using var loader = await OpenChildAsync(master);
            foreach (var node in new[] { master, follower, loader })
            {
                ExpectVersions(node, form, members);
            }
        }

        await using (var fromTheJournal = await OpenDurableMasterAsync(provider))
        {
            ExpectVersions(fromTheJournal, form, members);
            await fromTheJournal.CheckpointAsync();
        }

        await using var fromTheBase = await OpenDurableMasterAsync(provider);
        ExpectVersions(fromTheBase, form, members);
        foreach (var member in members)
        {
            Rename(member, "after the reopen");
            await Write(fromTheBase, "replace", member);
        }
    }

    private static void ExpectVersions(EngineDatabase node, VersionForm form, object[] members)
    {
        Assert.Equal(VersionOf(form.Read(node, 1)!), VersionOf(members[0]));
        Assert.Equal(VersionOf(form.Read(node, 2)!), VersionOf(members[1]));
        Assert.Equal(VersionOf(form.Read(node, 4)!), VersionOf(members[2]));
    }
}
