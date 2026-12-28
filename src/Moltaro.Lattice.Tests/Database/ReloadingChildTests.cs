namespace Moltaro.Lattice.Tests.Database;

// A child whose master no longer holds what it lacks loads the current data by itself. The application keeps the database
// it opened and everything it got from it, and writes no code for the reload.
public sealed class ReloadingChildTests
{
    // An in-memory master that is opened again starts another database, at the address of the first.
    [Fact]
    public async Task A_child_whose_in_memory_master_was_opened_again_loads_its_database_and_the_sets_of_the_application_go_on_working()
    {
        await using var first = await TestDatabases.OpenListeningMasterAsync();
        await first.Users().InsertAsync(new User { Id = 1, Name = "Ada" });
        await using var address = FailingLink.Start(first.ListenUri!, seed: 1);
        await using var child = await TestData.OpenChildAsync(address.Address);
        var users = child.Users();
        Assert.Equal("Ada", users.Get(1)!.Name);

        await using var second = await TestDatabases.OpenListeningMasterAsync();
        await second.Users().InsertAsync(new User { Id = 2, Name = "Grace" });
        address.LeadTo(second.ListenUri!);
        await first.CloseAsync();

        await Eventually.HoldsAsync(() => users.TryGet(2, out _), () => $"The child did not load the database of its new master: it reports {child.GetLocalStatus().Reason}.");
        Assert.False(users.TryGet(1, out _));
        await users.InsertAsync(new User { Id = 3, Name = "Edsger" });
        Assert.Equal([2L, 3L], users.Enumerate().Select(user => user.Id).Order());
        Assert.Equal("Edsger", second.Users().Get(3)!.Name);
    }
}
