namespace Moltaro.Lattice.AspNet.Identity.Tests;

// The Identity managers of one unit of work, and the stores they use.
internal sealed class IdentityScope(AsyncServiceScope scope) : IAsyncDisposable
{
    public UserManager<AppUser> Users => scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();

    public RoleManager<AppRole> Roles => scope.ServiceProvider.GetRequiredService<RoleManager<AppRole>>();

    public SignInManager<AppUser> SignIn => scope.ServiceProvider.GetRequiredService<SignInManager<AppUser>>();

    public IUserStore<AppUser> UserStore => scope.ServiceProvider.GetRequiredService<IUserStore<AppUser>>();

    public IRoleStore<AppRole> RoleStore => scope.ServiceProvider.GetRequiredService<IRoleStore<AppRole>>();

    public ValueTask DisposeAsync() => scope.DisposeAsync();
}
