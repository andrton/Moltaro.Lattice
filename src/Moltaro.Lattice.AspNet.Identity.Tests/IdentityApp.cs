using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.AspNet.Identity.Tests;

// An application with ASP.NET Core Identity on a Lattice database, set up the way an
// application does it: a database with the application's schema, Identity, and the
// Lattice stores in place of the Entity Framework ones.
internal sealed class IdentityApp : IAsyncDisposable
{
    private readonly ServiceProvider _services;

    private IdentityApp(ILatticeDatabase database, ServiceProvider services)
    {
        Database = database;
        _services = services;
    }

    // The database itself, to see what is stored without a store in between.
    public ILatticeDatabase Database { get; }

    // The stores use the database itself, or what the test makes of it.
    public static async Task<IdentityApp> StartAsync(
        Action<IdentityOptions>? configure = null,
        LatticeSchema? schema = null,
        IUserValidator<AppUser>? validator = null,
        Func<ILatticeDatabase, ILatticeDatabase>? decorate = null,
        long? readMemoryLimit = null)
    {
        var database = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = schema ?? AppSchema.Compiled,
            ReadMemoryLimit = readMemoryLimit,
        });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(decorate is null ? database : decorate(database));
        services
            .AddIdentityCore<AppUser>(options => configure?.Invoke(options))
            .AddRoles<AppRole>()
            .AddLatticeStores();

        // Runs after the standard validator of Identity.
        if (validator is not null)
        {
            services.AddSingleton(validator);
        }

        return new IdentityApp(database, services.BuildServiceProvider());
    }

    // One unit of work of the application, such as one web request: the stores are scoped.
    public IdentityScope NewScope() => new(_services.CreateAsyncScope());

    // Stores a user in a unit of work of its own and returns its id.
    public async Task<string> AddUserAsync(string userName)
    {
        await using var scope = NewScope();
        var user = new AppUser { UserName = userName };
        Assert.True((await scope.Users.CreateAsync(user)).Succeeded);
        return user.Id;
    }

    // Stores a role in a unit of work of its own and returns its id.
    public async Task<string> AddRoleAsync(string name)
    {
        await using var scope = NewScope();
        var role = new AppRole(name);
        Assert.True((await scope.Roles.CreateAsync(role)).Succeeded);
        return role.Id;
    }

    // Another unit of work reads the user, changes it and saves it. Every copy read before is outdated then.
    public async Task ChangeUserAsync(string userId)
    {
        await using var scope = NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        user.AccessFailedCount++;
        Assert.True((await scope.Users.UpdateAsync(user)).Succeeded);
    }

    // The version the stored user has now, which an application may take over into an outdated copy.
    public string? StoredStamp(string userId) => Database.Set<AppUser>().Get(userId)!.ConcurrencyStamp;

    // How many entities the database holds for one value of an index.
    public int Count(string entityName, string indexName, string value) =>
        Database.Set(entityName).Index(indexName).Find(IndexKey.Equal(value)).Count();

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await Database.DisposeAsync();
    }
}
