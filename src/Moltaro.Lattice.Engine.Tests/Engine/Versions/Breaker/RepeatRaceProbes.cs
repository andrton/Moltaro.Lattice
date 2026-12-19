using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Versions.Breaker.VersionedSchema;
using static Moltaro.Lattice.Engine.Tests.Engine.Versions.Breaker.VersionForm;

namespace Moltaro.Lattice.Engine.Tests.Engine.Versions.Breaker;

// Probes of the breaker against "a repeat returns the original result, writes back the version that write
// produced and never executes a second time" (docs/work/epic-1/sprints/s33f.md, "Contract of part 5",
// "Repeat" and "Write-back"), with the repeat racing its first attempt: the first attempt held in the commit
// of a MemoryOnly master (HeldPersistence) or of a Durable one (ControlledProvider), held on a child that
// does not apply what it receives (SuspendApplying), or held before it is admitted at all, in the capture of
// its new ID (OperationSubmitting), so that the repeat comes first. A changed input is refused, the version a
// replace or a delete checks being one, the version an insert or an upsert ignores not.
public sealed class RepeatRaceProbes
{
    public static IEnumerable<TheoryDataRow<string, bool, bool>> Writes()
    {
        foreach (var kind in new[] { "insert", "replace", "upsert", "delete" })
        {
            foreach (var row in VersionForm.All)
            {
                var (int64Version, byClass) = row.Data;
                yield return new(kind, int64Version, byClass);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task Repeat_while_the_first_attempt_is_held_in_the_commit_of_the_master_joins_it_and_leaves_its_version_in_both_objects(string kind, bool int64Version, bool byClass)
    {
        var form = new VersionForm(int64Version, byClass);
        var storage = new HeldPersistence(holding: false);
        var captured = default(LatticeOperationId);
        await using var master = await OpenMasterAsync(storage, id => captured = id);
        var (original, repeated) = await PrepareAsync(master, form, kind);
        var before = master.Position;

        try
        {
            storage.Hold();
            var first = Write(master, kind, original);
            await storage.NextAsync();
            var repeat = Write(master, kind, repeated, captured);
            Assert.False(repeat.IsCompleted);

            storage.ReleaseAll();
            var result = await first.WaitAsync(TestWait.Bound);
            Assert.Equal(result, await repeat.WaitAsync(TestWait.Bound));
        }
        finally
        {
            storage.ReleaseAll();
        }

        ExpectOneEffect(master, form, kind, before, original, repeated);
        Assert.Single(storage.Commits, commit => commit.FirstSequence > PositionSequenceOf(before));
    }

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task Repeat_through_a_child_while_the_first_attempt_is_held_in_the_commit_of_the_master_joins_it_and_leaves_its_version_in_both_objects(string kind, bool int64Version, bool byClass)
    {
        var form = new VersionForm(int64Version, byClass);
        var storage = new HeldPersistence(holding: false);
        var captured = default(LatticeOperationId);
        await using var master = await OpenMasterAsync(storage);
        await using var child = await OpenChildAsync(master, id => captured = id);
        var (original, repeated) = await PrepareAsync(master, form, kind, child);
        var before = master.Position;

        try
        {
            storage.Hold();
            var first = Write(child, kind, original);
            await storage.NextAsync();
            var repeat = Write(child, kind, repeated, captured);

            storage.ReleaseAll();
            var result = await first.WaitAsync(TestWait.Bound);
            Assert.Equal(result, await repeat.WaitAsync(TestWait.Bound));
        }
        finally
        {
            storage.ReleaseAll();
        }

        ExpectOneEffect(master, form, kind, before, original, repeated);
        await child.WaitForPositionAsync(master.Position);
        ExpectOneEffect(child, form, kind, before, original, repeated);
    }

    // The first attempt is committed on the master, and its reply waits on a child that applies nothing.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task Repeat_through_a_child_that_has_not_applied_the_first_attempt_returns_its_result_without_a_second_effect(string kind, bool int64Version, bool byClass)
    {
        var form = new VersionForm(int64Version, byClass);
        var captured = default(LatticeOperationId);
        await using var master = await OpenMasterAsync();
        await using var child = await OpenChildAsync(master, id => captured = id);
        var (original, repeated) = await PrepareAsync(master, form, kind, child);
        var before = master.Position;

        Task<LatticeWriteResult> first;
        Task<LatticeWriteResult> repeat;
        using (child.SuspendApplying())
        {
            first = Write(child, kind, original);
            await Eventually.HoldsAsync(() => master.Position != before, "The master did not commit the first attempt.");
            repeat = Write(child, kind, repeated, captured);
            Assert.False(first.IsCompleted);
        }

        var result = await first.WaitAsync(TestWait.Bound);
        Assert.Equal(result, await repeat.WaitAsync(TestWait.Bound));
        ExpectOneEffect(master, form, kind, before, original, repeated);
        await child.WaitForPositionAsync(master.Position);
        ExpectOneEffect(child, form, kind, before, original, repeated);
    }

    // The first attempt has its new ID and is held in the capture before it is admitted: the repeat executes
    // under that ID, and the first attempt then finds it and returns its result.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task Repeat_that_overtakes_its_first_attempt_on_the_master_executes_once_and_the_first_attempt_returns_its_result(string kind, bool int64Version, bool byClass)
    {
        var form = new VersionForm(int64Version, byClass);
        using var held = new HeldEngineCallback();
        var arm = 0;
        var captured = default(LatticeOperationId);
        await using var master = await OpenMasterAsync(capture: id =>
        {
            if (Interlocked.Exchange(ref arm, 0) == 1)
            {
                captured = id;
                held.Hold();
            }
        });
        var (original, repeated) = await PrepareAsync(master, form, kind);
        var before = master.Position;

        Volatile.Write(ref arm, 1);
        var first = Task.Run(() => Write(master, kind, original));
        await held.ReachedAsync(first);
        var result = await Write(master, kind, repeated, captured).WaitAsync(TestWait.Bound);
        held.Release();

        Assert.Equal(result, await first.WaitAsync(TestWait.Bound));
        ExpectOneEffect(master, form, kind, before, original, repeated);
    }

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task Repeat_that_overtakes_its_first_attempt_on_a_child_executes_once_and_the_first_attempt_returns_its_result(string kind, bool int64Version, bool byClass)
    {
        var form = new VersionForm(int64Version, byClass);
        using var held = new HeldEngineCallback();
        var arm = 0;
        var captured = default(LatticeOperationId);
        await using var master = await OpenMasterAsync();
        await using var child = await OpenChildAsync(master, id =>
        {
            if (Interlocked.Exchange(ref arm, 0) == 1)
            {
                captured = id;
                held.Hold();
            }
        });
        var (original, repeated) = await PrepareAsync(master, form, kind, child);
        var before = master.Position;

        Volatile.Write(ref arm, 1);
        var first = Task.Run(() => Write(child, kind, original));
        await held.ReachedAsync(first);
        var result = await Write(child, kind, repeated, captured).WaitAsync(TestWait.Bound);
        held.Release();

        Assert.Equal(result, await first.WaitAsync(TestWait.Bound));
        ExpectOneEffect(master, form, kind, before, original, repeated);
        await child.WaitForPositionAsync(master.Position);
        ExpectOneEffect(child, form, kind, before, original, repeated);
    }

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task Repeat_on_a_durable_master_while_the_first_attempt_is_held_in_the_store_joins_it_and_leaves_its_version_in_both_objects(string kind, bool int64Version, bool byClass)
    {
        var form = new VersionForm(int64Version, byClass);
        var provider = new ControlledProvider();
        var captured = default(LatticeOperationId);
        await using var master = await OpenDurableMasterAsync(provider, id => captured = id);
        await using var child = await OpenChildAsync(master);
        var (original, repeated) = await PrepareAsync(master, form, kind);
        var before = master.Position;

        using var held = new HeldEngineCallback();
        provider.Committing = _ => held.HoldAsync();
        var first = Write(master, kind, original);
        await held.ReachedAsync(first);
        provider.Committing = null;
        var repeat = Write(master, kind, repeated, captured);
        held.Release();

        var result = await first.WaitAsync(TestWait.Bound);
        Assert.Equal(result, await repeat.WaitAsync(TestWait.Bound));
        ExpectOneEffect(master, form, kind, before, original, repeated);
        Assert.Single(provider.Journal, entry => entry.OperationId == captured);
        await child.WaitForPositionAsync(master.Position);
        ExpectOneEffect(child, form, kind, before, original, repeated);
    }

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task Repeat_through_a_child_of_a_durable_master_while_the_first_attempt_is_held_in_the_store_joins_it(string kind, bool int64Version, bool byClass)
    {
        var form = new VersionForm(int64Version, byClass);
        var provider = new ControlledProvider();
        var captured = default(LatticeOperationId);
        await using var master = await OpenDurableMasterAsync(provider);
        await using var child = await OpenChildAsync(master, id => captured = id);
        var (original, repeated) = await PrepareAsync(master, form, kind, child);
        var before = master.Position;

        using var held = new HeldEngineCallback();
        provider.Committing = _ => held.HoldAsync();
        var first = Write(child, kind, original);
        await held.ReachedAsync(first);
        provider.Committing = null;
        var repeat = Write(child, kind, repeated, captured);
        held.Release();

        var result = await first.WaitAsync(TestWait.Bound);
        Assert.Equal(result, await repeat.WaitAsync(TestWait.Bound));
        ExpectOneEffect(master, form, kind, before, original, repeated);
        Assert.Single(provider.Journal, entry => entry.OperationId == captured);
        await child.WaitForPositionAsync(master.Position);
        ExpectOneEffect(child, form, kind, before, original, repeated);
    }

    // The checked version is an input: a repeat of a replace or a delete given another version, while the first
    // attempt is held in the commit, is OperationConflict at once and leaves its object as it was; the first
    // attempt then commits. The version an insert or an upsert ignores is no input: such a repeat joins.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task Repeat_with_another_version_while_the_first_attempt_is_held_is_refused_only_where_the_version_is_an_input(string kind, bool int64Version, bool byClass)
    {
        var form = new VersionForm(int64Version, byClass);
        var storage = new HeldPersistence(holding: false);
        var captured = default(LatticeOperationId);
        await using var master = await OpenMasterAsync(storage, id => captured = id);
        await using var child = await OpenChildAsync(master);
        var (original, repeated) = await PrepareAsync(master, form, kind);
        var given = form.OtherVersion(VersionOf(repeated) ?? (form.Int64Version ? 1L : "x"));
        SetVersion(repeated, given);
        var before = master.Position;

        try
        {
            storage.Hold();
            var first = Write(master, kind, original);
            await storage.NextAsync();
            var onTheMaster = Write(master, kind, repeated, captured);
            var throughTheChild = Write(child, kind, form.Copy(child, repeated, 1), captured);
            if (kind is "replace" or "delete")
            {
                Assert.Equal(LatticeErrorEnum.OperationConflict, await OutcomeOf(onTheMaster));
                Assert.Equal(LatticeErrorEnum.OperationConflict, await OutcomeOf(throughTheChild));
                Assert.Equal(given, VersionOf(repeated));
            }

            storage.ReleaseAll();
            var result = await first.WaitAsync(TestWait.Bound);
            if (kind is "insert" or "upsert")
            {
                Assert.Equal(result, await onTheMaster.WaitAsync(TestWait.Bound));
                Assert.Equal(result, await throughTheChild.WaitAsync(TestWait.Bound));
                Assert.Equal(VersionOf(original), VersionOf(repeated));
            }
        }
        finally
        {
            storage.ReleaseAll();
        }

        Assert.Equal(PositionSequenceOf(before) + 1, PositionSequenceOf(master.Position));
    }

    public static IEnumerable<TheoryDataRow<string, bool, bool, string>> WritesOnEachMaster()
    {
        foreach (var row in Writes())
        {
            var (kind, int64Version, byClass) = row.Data;
            yield return new(kind, int64Version, byClass, "MemoryOnly");
            yield return new(kind, int64Version, byClass, "Durable");
            yield return new(kind, int64Version, byClass, "MemoryOnly, the repeat through a child");
        }
    }

    // The first attempt waits behind a commit that is held, so it is not dispatched yet; a repeat joins it; then
    // the token of the first attempt, and only that one, is cancelled. The write has at most one effect, a call
    // that succeeds leaves in its object the version of that effect, a call that fails leaves its object as it
    // was, and the repeat, whose token nobody cancelled, does not end as cancelled.
    [Theory]
    [MemberData(nameof(WritesOnEachMaster))]
    public async Task First_attempt_cancelled_while_a_repeat_waits_on_it_leaves_at_most_one_effect_and_does_not_cancel_the_repeat(string kind, bool int64Version, bool byClass, string setup)
    {
        var durable = setup is "Durable";
        var form = new VersionForm(int64Version, byClass);
        var storage = new HeldPersistence(holding: false);
        var provider = new ControlledProvider();
        var captured = default(LatticeOperationId);
        await using var master = durable
            ? await OpenDurableMasterAsync(provider, id => captured = id)
            : await OpenMasterAsync(storage, id => captured = id);
        await using var child = setup.EndsWith("child", StringComparison.Ordinal) ? await OpenChildAsync(master) : null;
        var (original, prepared) = await PrepareAsync(master, form, kind);
        if (child is not null)
        {
            await child.WaitForPositionAsync(master.Position);
        }

        var repeated = child is null ? prepared : form.Copy(child, prepared, 1);
        var originalVersion = VersionOf(original);
        var repeatedVersion = VersionOf(repeated);
        var before = master.Position;
        using var cancellation = new CancellationTokenSource();
        using var held = new HeldEngineCallback();

        string firstOutcome;
        string repeatOutcome;
        try
        {
            Task<LatticeWriteResult> blocker;
            if (durable)
            {
                provider.Committing = _ => held.HoldAsync();
                blocker = Write(master, "insert", form.New(master, 50, "blocker"));
                await held.ReachedAsync(blocker);
                provider.Committing = null;
            }
            else
            {
                storage.Hold();
                blocker = Write(master, "insert", form.New(master, 50, "blocker"));
                await storage.NextAsync();
            }

            var first = Write(master, kind, original, cancellationToken: cancellation.Token);
            var repeat = Write(child ?? master, kind, repeated, captured);
            await cancellation.CancelAsync();
            storage.ReleaseAll();
            held.Release();

            await blocker.WaitAsync(TestWait.Bound);
            firstOutcome = await DescribeAsync(first);
            repeatOutcome = await DescribeAsync(repeat);
        }
        finally
        {
            storage.ReleaseAll();
            held.Release();
        }

        var effects = PositionSequenceOf(master.Position) - PositionSequenceOf(before) - 1;
        var status = (await master.GetOperationStatusAsync(captured)).State;
        var trace = $"First attempt: {firstOutcome}; repeat: {repeatOutcome}; positions taken by the write: {effects}; status of the ID: {status}.";
        Assert.True(effects <= 1, trace);
        Assert.True(firstOutcome is "success" or "cancelled", trace);
        var stored = form.Read(master, 1);
        if (repeatOutcome is "success")
        {
            Assert.True(effects == 1, trace);
            Assert.Equal(kind is "delete" ? repeatedVersion : VersionOf(stored!), VersionOf(repeated));
        }
        else
        {
            Assert.Equal(repeatedVersion, VersionOf(repeated));
        }

        if (firstOutcome is "cancelled")
        {
            Assert.Equal(originalVersion, VersionOf(original));
        }

        // A write that had no effect can still be made under its ID: one more repeat executes it once.
        if (effects == 0)
        {
            await Write(master, kind, form.Copy(master, repeated, 1), captured).WaitAsync(TestWait.Bound);
            Assert.Equal(PositionSequenceOf(before) + 2, PositionSequenceOf(master.Position));
        }

        Assert.True(repeatOutcome is not "cancelled", trace);
    }

    // success, cancelled, or the code of the LatticeException the write ends with.
    private static async Task<string> DescribeAsync(Task<LatticeWriteResult> write)
    {
        try
        {
            return (await OutcomeOf(write))?.ToString() ?? "success";
        }
        catch (OperationCanceledException)
        {
            return "cancelled";
        }
    }

    // A write with no effect, a delete of an absent key, waits behind a held commit and a repeat joins it: both
    // return its result, which changed nothing.
    [Fact]
    public async Task Repeat_of_a_write_with_no_effect_while_it_waits_behind_a_held_commit_returns_its_result()
    {
        var storage = new HeldPersistence(holding: false);
        var captured = default(LatticeOperationId);
        await using var master = await OpenMasterAsync(storage, id => captured = id);
        var accounts = master.Set<VersionedSchema.Account>();
        await accounts.InsertAsync(new VersionedSchema.Account { Id = 1, Name = "start" });

        try
        {
            storage.Hold();
            var blocker = accounts.InsertAsync(new VersionedSchema.Account { Id = 50, Name = "blocker" }).AsTask();
            await storage.NextAsync();
            var first = accounts.DeleteAsync(9L).AsTask();
            var repeat = accounts.DeleteAsync(9L, captured).AsTask();
            storage.ReleaseAll();

            await blocker.WaitAsync(TestWait.Bound);
            var result = await first.WaitAsync(TestWait.Bound);
            Assert.False(result.Changed);
            Assert.Equal(result, await repeat.WaitAsync(TestWait.Bound));
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    // The first attempt, a replace or a delete from a version a later write made stale, waits behind a held commit
    // and a repeat joins it: both fail with RevisionConflict, and neither object changes.
    [Theory]
    [MemberData(nameof(VersionForm.All), MemberType = typeof(VersionForm))]
    public async Task Repeat_joined_to_a_first_attempt_that_conflicts_gets_its_conflict_and_both_objects_stay_as_they_were(bool int64Version, bool byClass)
    {
        var form = new VersionForm(int64Version, byClass);
        var storage = new HeldPersistence(holding: false);
        var captured = default(LatticeOperationId);
        await using var master = await OpenMasterAsync(storage, id => captured = id);
        var (original, repeated) = await PrepareAsync(master, form, "replace");
        var version = VersionOf(original);

        try
        {
            storage.Hold();
            var later = Write(master, "replace", form.Read(master, 1)!);
            await storage.NextAsync();
            var first = Write(master, "replace", original);
            var repeat = Write(master, "replace", repeated, captured);
            storage.ReleaseAll();

            await later.WaitAsync(TestWait.Bound);
            Assert.Equal(LatticeErrorEnum.RevisionConflict, await OutcomeOf(first));
            Assert.Equal(LatticeErrorEnum.RevisionConflict, await OutcomeOf(repeat));
        }
        finally
        {
            storage.ReleaseAll();
        }

        Assert.Equal(version, VersionOf(original));
        Assert.Equal(version, VersionOf(repeated));
        Assert.Equal("start", NameOf(form.Read(master, 1)!));
    }

    // Two versions the database never assigned are two different inputs of a replace: the repeat of a replace
    // given one, with the other, is a changed input, refused with OperationConflict, though both conflict.
    [Theory]
    [InlineData(true, "1", "2")]
    [InlineData(false, "not a revision", "another text")]
    [InlineData(false, "", "not a revision")]
    public async Task Repeat_of_a_replace_given_another_version_the_database_never_assigned_is_refused_as_a_changed_input(bool int64Version, string? given, string? repeatedWith)
    {
        var form = new VersionForm(int64Version, ByClass: true);
        await using var master = await OpenMasterAsync();
        var (original, repeated) = await PrepareAsync(master, form, "replace");
        SetVersion(original, int64Version ? long.Parse(given!, System.Globalization.CultureInfo.InvariantCulture) : given);
        SetVersion(repeated, int64Version ? long.Parse(repeatedWith!, System.Globalization.CultureInfo.InvariantCulture) : repeatedWith);

        var failure = await Assert.ThrowsAsync<LatticeException>(() => Write(master, "replace", original));
        Assert.Equal(LatticeErrorEnum.RevisionConflict, failure.Error);

        Assert.Equal(LatticeErrorEnum.OperationConflict, await OutcomeOf(Write(master, "replace", repeated, failure.OperationId!.Value)));
    }

    // A batch of an insert, a replace and an upsert is repeated with new objects of the same inputs while it is
    // held in the commit: each member of the repeat holds the version of its member.
    [Theory]
    [MemberData(nameof(VersionForm.All), MemberType = typeof(VersionForm))]
    public async Task Repeat_of_a_batch_while_it_is_held_in_the_commit_leaves_each_member_the_version_of_its_member(bool int64Version, bool byClass)
    {
        var form = new VersionForm(int64Version, byClass);
        var storage = new HeldPersistence(holding: false);
        var captured = default(LatticeOperationId);
        await using var master = await OpenMasterAsync(storage);
        await using var child = await OpenChildAsync(master, id => captured = id);
        await Write(master, "insert", form.New(master, 2, "two"));
        await child.WaitForPositionAsync(master.Position);
        var replaced = form.Read(child, 2)!;
        Rename(replaced, "two again");
        object[] originals = [form.New(child, 1, "one"), replaced, form.New(child, 3, "three")];
        object[] repeats = [form.Copy(child, originals[0], 1), form.Copy(child, originals[1], 2), form.Copy(child, originals[2], 3)];
        string[] kinds = ["insert", "replace", "upsert"];
        using var batch = child.CreateWriteBatch();
        using var repeatBatch = child.CreateWriteBatch();
        for (var place = 0; place < kinds.Length; place++)
        {
            Add(batch, kinds[place], originals[place]);
            Add(repeatBatch, kinds[place], repeats[place]);
        }

        var before = master.Position;
        LatticeWriteResult result;
        try
        {
            storage.Hold();
            var first = batch.CommitAsync().AsTask();
            await storage.NextAsync();
            Assert.Equal(LatticeOperationStateEnum.Pending, (await master.GetOperationStatusAsync(captured)).State);
            var repeat = repeatBatch.CommitAsync(captured).AsTask();
            storage.ReleaseAll();

            result = await first.WaitAsync(TestWait.Bound);
            Assert.Equal(result, await repeat.WaitAsync(TestWait.Bound));
        }
        finally
        {
            storage.ReleaseAll();
        }

        Assert.Equal(PositionSequenceOf(before) + 1, PositionSequenceOf(master.Position));
        for (var place = 0; place < kinds.Length; place++)
        {
            Assert.Equal(VersionOf(originals[place]), VersionOf(repeats[place]));
            Assert.Equal(VersionOf(form.Read(master, place + 1)!), VersionOf(repeats[place]));
        }
    }

    // The entity 1 that the write of the kind addresses, read on the node that sends the write, and a second
    // object of the same inputs for the repeat. A replace and a delete find it inserted; an upsert replaces it; an
    // insert finds no entity.
    private static async Task<(object Original, object Repeated)> PrepareAsync(EngineDatabase master, VersionForm form, string kind,
        EngineDatabase? sender = null)
    {
        sender ??= master;
        if (kind is not "insert")
        {
            await Write(master, "insert", form.New(master, 1, "start"));
        }

        await sender.WaitForPositionAsync(master.Position);
        var original = kind is "insert" ? form.New(sender, 1, "inserted") : form.Read(sender, 1)!;
        Rename(original, $"{kind} once");
        return (original, form.Copy(sender, original, 1));
    }

    // The write took one position; the entity is what it left, and both objects hold the version of that state,
    // or, after a delete, the version they were given.
    private static void ExpectOneEffect(EngineDatabase node, VersionForm form, string kind, LatticePosition before, object original, object repeated)
    {
        Assert.Equal(PositionSequenceOf(before) + 1, PositionSequenceOf(node.Position));
        var stored = form.Read(node, 1);
        if (kind is "delete")
        {
            Assert.Null(stored);
            Assert.Equal(VersionOf(original), VersionOf(repeated));
            return;
        }

        Assert.NotNull(stored);
        Assert.Equal($"{kind} once", NameOf(stored));
        Assert.Equal(VersionOf(stored), VersionOf(original));
        Assert.Equal(VersionOf(stored), VersionOf(repeated));
    }

    private static ulong PositionSequenceOf(LatticePosition position) => position.Sequence;
}
