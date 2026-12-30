using Moltaro.Lattice.Engine;

namespace Moltaro.Lattice.Tests.Indexes.Search;

// Find with options answers at once from what this node has, as the lazy Find does (ILatticeIndex): a
// child that has not applied a write of its master returns the matches without it, and after a wait for
// the position of that write the matches with it. Options are required. What the matches and pages are is
// stated against the model (Indexes.Model.ModelRun); the refusals of a key, of a read limit and after a
// close by IndexKeyArgumentTests, SearchReadLimitsTests and SearchAfterCloseTests.
public sealed class FindWithOptionsTests
{
    [Fact]
    public async Task Child_answers_at_once_with_what_it_has_applied_and_after_a_wait_for_a_position_with_the_write_at_it()
    {
        await using var master = await TestDatabases.OpenListeningMasterAsync();
        await master.Users().InsertAsync(new User { Id = 1, Name = "Ada", Age = 36 });
        await using var child = await TestDatabases.OpenChildAsync(master);
        var byClass = child.Users().Index("ByAgeAndName");
        var byName = child.Set("User").Index("ByAgeAndName");
        var options = new LatticeFindOptions();
        LatticeWriteResult written;

        using (((EngineDatabase)child).SuspendApplying())
        {
            written = await master.Users().InsertAsync(new User { Id = 2, Name = "Grace", Age = 36 });

            Assert.Equal([1L], byClass.Find(IndexKey.Equal(36), options).Items.Select(user => user.Id));
            Assert.Equal([1L], byName.Find(IndexKey.Equal(36), options).Items.Select(record => record.Get<long>("Id")));
        }

        await child.WaitForPositionAsync(written.Position);

        Assert.Equal([1L, 2L], byClass.Find(IndexKey.Equal(36), options).Items.Select(user => user.Id));
        Assert.Equal([1L, 2L], byName.Find(IndexKey.Equal(36), options).Items.Select(record => record.Get<long>("Id")));
    }

    [Fact]
    public async Task Search_without_options_is_ArgumentNullException_at_the_call_through_a_class_and_by_name()
    {
        await using var database = await TestDatabases.OpenMasterAsync();
        var byClass = database.Users().Index("ByEmail");
        var byName = database.Set("User").Index("ByEmail");

        Assert.Throws<ArgumentNullException>(() => byClass.Find(IndexKey.Equal("ada@example.org"), (LatticeFindOptions)null!));
        Assert.Throws<ArgumentNullException>(() => byName.Find(IndexKey.Equal("ada@example.org"), (LatticeFindOptions)null!));
    }
}
