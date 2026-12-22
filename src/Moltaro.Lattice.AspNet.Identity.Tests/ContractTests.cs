namespace Moltaro.Lattice.AspNet.Identity.Tests;

// The registration of the stores in the services of the application.
public sealed class ContractTests
{
    [Fact]
    public async Task Stores_are_registered_and_report_what_they_will_support()
    {
        await using var app = await IdentityApp.StartAsync();
        await using var scope = app.NewScope();
        var users = scope.Users;

        Assert.True(users.SupportsUserPassword);
        Assert.True(users.SupportsUserEmail);
        Assert.True(users.SupportsUserPhoneNumber);
        Assert.True(users.SupportsUserSecurityStamp);
        Assert.True(users.SupportsUserLockout);
        Assert.True(users.SupportsUserTwoFactor);
        Assert.True(users.SupportsUserRole);
        Assert.True(users.SupportsUserClaim);
        Assert.True(users.SupportsUserLogin);
        Assert.True(users.SupportsUserAuthenticationTokens);
        Assert.True(users.SupportsUserAuthenticatorKey);
        Assert.True(users.SupportsUserTwoFactorRecoveryCodes);
        Assert.True(users.SupportsUserPasskey);
        Assert.True(users.SupportsQueryableUsers);
        Assert.True(scope.Roles.SupportsRoleClaims);
        Assert.True(scope.Roles.SupportsQueryableRoles);
    }

    [Fact]
    public async Task Stores_can_use_a_named_database()
    {
        await using var database = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = AppSchema.Compiled,
        });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKeyedSingleton("identity", database);
        services.AddIdentityCore<AppUser>().AddRoles<AppRole>().AddLatticeStores("identity");
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IUserStore<AppUser>>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IRoleStore<AppRole>>());
    }

    [Fact]
    public async Task Stores_refuse_a_database_whose_schema_cannot_hold_the_identity_data()
    {
        await using var database = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = AppSchema.CompileWith(tables => tables.Remove(tables.Table("IdentityUserLogin"))),
        });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(database);
        services.AddIdentityCore<AppUser>().AddRoles<AppRole>().AddLatticeStores();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        // The mistake is reported when the store is asked for, not when data is half written.
        AppSchema.ExpectInvalid(() => scope.ServiceProvider.GetRequiredService<IUserStore<AppUser>>(), "entity type 'IdentityUserLogin' is missing");
        AppSchema.ExpectInvalid(() => scope.ServiceProvider.GetRequiredService<IRoleStore<AppRole>>(), "entity type 'IdentityUserLogin' is missing");
    }

    [Fact]
    public async Task User_manager_throws_when_created_with_ProtectPersonalData_because_the_store_does_not_protect_personal_data()
    {
        await using var database = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = AppSchema.Compiled,
        });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(database);
        services.AddIdentityCore<AppUser>(options => options.Stores.ProtectPersonalData = true).AddRoles<AppRole>().AddLatticeStores();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var exception = Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>());
        Assert.Contains("IProtectedUserStore", exception.Message);
    }

    [Fact]
    public void Only_string_keys_are_supported()
    {
        var services = new ServiceCollection();

        Assert.Throws<InvalidOperationException>(() => services.AddIdentityCore<IdentityUser<Guid>>().AddLatticeStores());
    }
}
