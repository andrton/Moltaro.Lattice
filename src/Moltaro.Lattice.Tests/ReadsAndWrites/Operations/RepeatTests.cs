namespace Moltaro.Lattice.Tests.ReadsAndWrites.Operations;

// A write repeated with repeatOf, the operation ID of the write whose reply was lost (the remarks of
// ILatticeSet<TEntity>, "Repeat"): it returns the original result and adds no second effect, a write
// that had no effect included; a changed input is OperationConflict; a default ID is ArgumentException
// at the call of every repeat. The repeat of an update, a delete by key and a batch, and through a
// child, is stated by OperationReplayTests and ReferenceRetryTests; here a child repeats only a delete
// that found no entity.
public sealed class RepeatTests
{
    [Theory]
    [InlineData("insert", true)]
    [InlineData("insert", false)]
    [InlineData("replace", true)]
    [InlineData("replace", false)]
    [InlineData("upsert", true)]
    [InlineData("upsert", false)]
    [InlineData("delete", true)]
    [InlineData("delete", false)]
    public async Task Repeat_after_a_lost_reply_returns_the_original_result_and_the_change_made_since_stays(string write, bool byClass)
    {
        await using var master = await TestDatabases.OpenMasterAsync();
        var users = master.Users();
        var form = WriteForm.Of(master, write, byClass);
        if (write is "replace" or "delete")
        {
            await users.InsertAsync(new User { Id = 1, Name = "Ada" });
        }

        var input = new User { Id = 1, Name = "Ada Lovelace" };
        var original = await form.Submit(input);
        var since = await users.UpsertAsync(new User { Id = 1, Name = "Ada King" });

        var repeated = await form.Repeat(input, original.OperationId);

        Assert.Equal(original, repeated);
        Assert.Equal(since.Position, master.Position);
        Assert.Equal("Ada King", users.Get(1L)!.Name);
    }

    [Theory]
    [InlineData("delete by key", true, false)]
    [InlineData("delete by key", false, false)]
    [InlineData("delete", true, false)]
    [InlineData("delete", false, false)]
    [InlineData("delete in a batch", true, false)]
    [InlineData("delete in a batch", false, false)]
    [InlineData("delete by key", true, true)]
    [InlineData("delete", false, true)]
    [InlineData("delete in a batch", true, true)]
    public async Task Repeat_of_a_delete_that_found_no_entity_returns_that_result_and_leaves_the_entity_created_since(string write, bool byClass, bool throughAChild)
    {
        await using var master = throughAChild ? await TestDatabases.OpenListeningMasterAsync() : await TestDatabases.OpenMasterAsync();
        await using var child = throughAChild ? await TestDatabases.OpenChildAsync(master) : null;
        var users = master.Users();
        var form = WriteForm.Of(child ?? master, write, byClass);
        var absent = new User { Id = 1, Name = "Ada" };

        var original = await form.Submit(absent);
        var created = await users.InsertAsync(new User { Id = 1, Name = "Ada" });

        var repeated = await form.Repeat(absent, original.OperationId);

        Assert.False(original.Changed);
        Assert.Equal(original, repeated);
        Assert.Equal(created.Position, master.Position);
        Assert.Equal("Ada", users.Get(1L)!.Name);
    }

    [Theory]
    [InlineData("insert", true)]
    [InlineData("insert", false)]
    [InlineData("replace", true)]
    [InlineData("replace", false)]
    [InlineData("upsert", true)]
    [InlineData("upsert", false)]
    [InlineData("delete", true)]
    [InlineData("delete", false)]
    public async Task Repeat_with_a_changed_input_is_refused_with_OperationConflict_and_changes_nothing(string write, bool byClass)
    {
        await using var master = await TestDatabases.OpenMasterAsync();
        var users = master.Users();
        var form = WriteForm.Of(master, write, byClass);
        await users.InsertAsync(new User { Id = 2, Name = "Grace" });
        if (write is "replace" or "delete")
        {
            await users.InsertAsync(new User { Id = 1, Name = "Ada" });
        }

        var input = new User { Id = 1, Name = "Ada Lovelace" };
        var original = await form.Submit(input);
        var after = master.Position;

        // A delete given the entity of a type without a version takes only its key.
        var changed = write is "delete" ? new User { Id = 2, Name = "Ada Lovelace" } : new User { Id = 1, Name = "Ada King" };

        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () => form.Repeat(changed, original.OperationId));

        Assert.Equal(after, master.Position);
        Assert.Equal(write is "delete" ? null : "Ada Lovelace", users.Get(1L)?.Name);
        Assert.Equal("Grace", users.Get(2L)!.Name);
        Assert.Equal(original, await form.Repeat(input, original.OperationId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Repeat_of_a_delete_by_object_of_a_type_without_a_version_given_the_same_key_and_another_name_returns_the_original_result(bool byClass)
    {
        await using var master = await TestDatabases.OpenMasterAsync();
        var users = master.Users();
        var form = WriteForm.Of(master, "delete", byClass);
        await users.InsertAsync(new User { Id = 1, Name = "Ada" });

        var original = await form.Submit(new User { Id = 1, Name = "Ada" });
        var after = master.Position;

        // The input of a delete given the entity of a type without a version is its key alone.
        var repeated = await form.Repeat(new User { Id = 1, Name = "Ada Lovelace" }, original.OperationId);

        Assert.True(original.Changed);
        Assert.Equal(original, repeated);
        Assert.Equal(after, master.Position);
        Assert.Null(users.Get(1L));
    }

    [Fact]
    public async Task Default_id_given_as_repeatOf_is_ArgumentException_at_the_call_of_every_repeat()
    {
        await using var master = await TestDatabases.OpenMasterAsync();
        var users = master.Users();
        var records = master.Set("User");
        await users.InsertAsync(new User { Id = 1, Name = "Ada" });
        Assert.True(users.TryGet(1L, out var ada, out var revision));
        var record = records.Get(1L)!;
        var before = master.Position;
        var none = default(LatticeOperationId);

        ExpectRefusedAtTheCall(() => users.InsertAsync(ada, none));
        ExpectRefusedAtTheCall(() => users.ReplaceAsync(ada, none));
        ExpectRefusedAtTheCall(() => users.UpsertAsync(ada, none));
        ExpectRefusedAtTheCall(() => users.DeleteAsync(ada, none));
        ExpectRefusedAtTheCall(() => users.DeleteAsync(1L, none));

        ExpectRefusedAtTheCall(() => records.InsertAsync(record, none));
        ExpectRefusedAtTheCall(() => records.ReplaceAsync(record, none));
        ExpectRefusedAtTheCall(() => records.UpsertAsync(record, none));
        ExpectRefusedAtTheCall(() => records.DeleteAsync(record, none));
        ExpectRefusedAtTheCall(() => records.DeleteAsync(1L, none));

        using var batch = master.CreateWriteBatch();
        batch.Upsert(ada);
        ExpectRefusedAtTheCall(() => batch.CommitAsync(none));

        var update = users.CreateUpdate(1L);
        update.Assign("Name", "Ada Lovelace");
        ExpectRefusedAtTheCall(() => update.CommitAsync(none));
        ExpectRefusedAtTheCall(() => update.CommitAsync(revision, none));

        Assert.Equal(before, master.Position);
        Assert.Equal("Ada", users.Get(1L)!.Name);
    }

    private static void ExpectRefusedAtTheCall(Func<ValueTask<LatticeWriteResult>> repeat) =>
        Assert.Throws<ArgumentException>(() => { _ = repeat(); });

    // One write of a user in one form, through the class or by name: submitted as a new write, and
    // repeated under the operation ID of an earlier one.
    private sealed record WriteForm(
        Func<User, ValueTask<LatticeWriteResult>> Submit,
        Func<User, LatticeOperationId, ValueTask<LatticeWriteResult>> Repeat)
    {
        public static WriteForm Of(ILatticeDatabase database, string write, bool byClass)
        {
            var users = database.Users();
            var records = database.Set("User");

            LatticeRecord RecordOf(User user) => new(records.EntityType)
            {
                ["Id"] = user.Id,
                ["Name"] = user.Name,
                ["Enabled"] = user.Enabled,
            };

            return (write, byClass) switch
            {
                ("insert", true) => new(user => users.InsertAsync(user), (user, id) => users.InsertAsync(user, id)),
                ("insert", false) => new(user => records.InsertAsync(RecordOf(user)), (user, id) => records.InsertAsync(RecordOf(user), id)),
                ("replace", true) => new(user => users.ReplaceAsync(user), (user, id) => users.ReplaceAsync(user, id)),
                ("replace", false) => new(user => records.ReplaceAsync(RecordOf(user)), (user, id) => records.ReplaceAsync(RecordOf(user), id)),
                ("upsert", true) => new(user => users.UpsertAsync(user), (user, id) => users.UpsertAsync(user, id)),
                ("upsert", false) => new(user => records.UpsertAsync(RecordOf(user)), (user, id) => records.UpsertAsync(RecordOf(user), id)),
                ("delete", true) => new(user => users.DeleteAsync(user), (user, id) => users.DeleteAsync(user, id)),
                ("delete", false) => new(user => records.DeleteAsync(RecordOf(user)), (user, id) => records.DeleteAsync(RecordOf(user), id)),
                ("delete by key", true) => new(user => users.DeleteAsync(user.Id), (user, id) => users.DeleteAsync(user.Id, id)),
                ("delete by key", false) => new(user => records.DeleteAsync(user.Id), (user, id) => records.DeleteAsync(user.Id, id)),
                ("delete in a batch", true) => new(
                    user => CommitAsync(database, batch => batch.Delete(user), null),
                    (user, id) => CommitAsync(database, batch => batch.Delete(user), id)),
                ("delete in a batch", false) => new(
                    user => CommitAsync(database, batch => batch.Delete(RecordOf(user)), null),
                    (user, id) => CommitAsync(database, batch => batch.Delete(RecordOf(user)), id)),
                _ => throw new ArgumentOutOfRangeException(nameof(write), write, "No such write."),
            };
        }

        private static async ValueTask<LatticeWriteResult> CommitAsync(ILatticeDatabase database, Action<ILatticeWriteBatch> add, LatticeOperationId? repeatOf)
        {
            using var batch = database.CreateWriteBatch();
            add(batch);

            return repeatOf is { } id ? await batch.CommitAsync(id) : await batch.CommitAsync();
        }
    }
}
