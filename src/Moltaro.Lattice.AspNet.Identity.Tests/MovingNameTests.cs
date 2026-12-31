using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Concurrency;

namespace Moltaro.Lattice.AspNet.Identity.Tests;

// Two users, or two roles, exchange their names in one batch, again and again. Somebody has each name at every moment, so
// that no lookup by a name meanwhile may say that nobody has it.
public sealed class MovingNameTests
{
    private const int Exchanges = 200;

    private const int Readers = 2;

    [Theory]
    [InlineData(StoresOnEnum.Master)]
    [InlineData(StoresOnEnum.Child)]
    public async Task Every_lookup_of_a_user_name_finds_a_user_while_two_users_exchange_theirs(StoresOnEnum storesOn)
    {
        await using var app = await IdentityApp.StartAsync(storesOn: storesOn);
        var ada = await app.AddUserAsync("ada");
        var grace = await app.AddUserAsync("grace");
        await using var scope = app.NewScope();
        var store = scope.UserStore;

        await ReadersAndWriter.RunAsync(
            Readers,
            _ => () => Assert.Equal("ADA", Found(store.FindByNameAsync("ADA", CancellationToken.None)).NormalizedUserName),
            () => ExchangeAsync(app, () => app.Database.Set<AppUser>().Get(ada)!, () => app.Database.Set<AppUser>().Get(grace)!, static (one, other) =>
            {
                (one.UserName, other.UserName) = (other.UserName, one.UserName);
                (one.NormalizedUserName, other.NormalizedUserName) = (other.NormalizedUserName, one.NormalizedUserName);
            }));
    }

    // The user is in both roles, so whichever has the name, its users are found.
    [Theory]
    [InlineData(StoresOnEnum.Master)]
    [InlineData(StoresOnEnum.Child)]
    public async Task Every_lookup_of_a_role_name_finds_a_role_while_two_roles_exchange_theirs(StoresOnEnum storesOn)
    {
        await using var app = await IdentityApp.StartAsync(storesOn: storesOn);
        var auditor = await app.AddRoleAsync("Auditor");
        var editor = await app.AddRoleAsync("Editor");
        var ada = await app.AddUserAsync("ada");
        await app.OnMasterAsync(async work =>
        {
            var user = (await work.Users.FindByIdAsync(ada))!;
            Assert.True((await work.Users.AddToRolesAsync(user, ["Auditor", "Editor"])).Succeeded);
        });
        await using var scope = app.NewScope();
        var roles = scope.RoleStore;
        var users = (IUserRoleStore<AppUser>)scope.UserStore;

        await ReadersAndWriter.RunAsync(
            Readers,
            reader => reader == 0
                ? () => Assert.Equal("AUDITOR", Found(roles.FindByNameAsync("AUDITOR", CancellationToken.None)).NormalizedName)
                : () => Assert.Equal(ada, Assert.Single(users.GetUsersInRoleAsync("AUDITOR", CancellationToken.None).Result).Id),
            () => ExchangeAsync(app, () => app.Database.Set<AppRole>().Get(auditor)!, () => app.Database.Set<AppRole>().Get(editor)!, static (one, other) =>
            {
                (one.Name, other.Name) = (other.Name, one.Name);
                (one.NormalizedName, other.NormalizedName) = (other.NormalizedName, one.NormalizedName);
            }));
    }

    // Each exchange is one batch on the master, and the next one begins with what it left.
    private static async Task ExchangeAsync<TEntity>(IdentityApp app, Func<TEntity> first, Func<TEntity> second, Action<TEntity, TEntity> exchange)
        where TEntity : class
    {
        for (var exchanged = 0; exchanged < Exchanges; exchanged++)
        {
            var (one, other) = (first(), second());
            exchange(one, other);
            using var batch = app.Database.CreateWriteBatch();
            batch.Replace(one);
            batch.Replace(other);
            await batch.CommitAsync();
        }
    }

    // A lookup answers at once.
    private static T Found<T>(Task<T?> lookup)
        where T : class
    {
        Assert.True(lookup.IsCompletedSuccessfully);
        Assert.NotNull(lookup.Result);

        return lookup.Result;
    }
}
