using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.AspNet.Identity.Tests;

// An application with ASP.NET Core Identity on a Lattice database, set up the way an
// application does it: a database with the application's schema, Identity, and the
// Lattice stores in place of the Entity Framework ones. With the stores on a child, a second
// application server works on the master, as another node of the application does.
internal sealed class IdentityApp : IAsyncDisposable
{
    private readonly ServiceProvider _services;
    private readonly ServiceProvider _masterServices;
    private readonly ILatticeDatabase? _child;

    private IdentityApp(ILatticeDatabase database, ILatticeDatabase? child, ServiceProvider services, ServiceProvider masterServices)
    {
        Database = database;
        _child = child;
        _services = services;
        _masterServices = masterServices;
    }

    // The master itself, to see what is stored without a store in between.
    public ILatticeDatabase Database { get; }

    // The stores use the database of their node, or what the test makes of it. A durable master keeps
    // its data in the store of the provider.
    public static async Task<IdentityApp> StartAsync(
        Action<IdentityOptions>? configure = null,
        LatticeSchema? schema = null,
        IUserValidator<AppUser>? validator = null,
        Func<ILatticeDatabase, ILatticeDatabase>? decorate = null,
        long? readMemoryLimit = null,
        StoresOnEnum storesOn = StoresOnEnum.Master,
        ILatticePersistenceProvider? provider = null)
    {
        var master = LatticeDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = provider is null ? LatticePersistenceModeEnum.MemoryOnly : LatticePersistenceModeEnum.Durable,
            PersistenceProvider = provider,
            Schema = schema ?? AppSchema.Compiled,
            ReadMemoryLimit = readMemoryLimit,
            ListenUri = storesOn == StoresOnEnum.Child ? LoopbackAddresses.NextListenUri() : null,
        });
        await ListenFailure.ExplainAsync(master.OpenAsync().AsTask());

        if (storesOn == StoresOnEnum.Master)
        {
            var services = BuildServices(decorate is null ? master : decorate(master), configure, validator);
            return new IdentityApp(master, null, services, services);
        }

        // A write through the child completes when the child has applied it, and a wait for a position ends
        // by the SynchronizationTimeout of the child; the test bounds both with TestWait.Bound.
        var child = LatticeDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = master.ListenUri,
            ReadMemoryLimit = readMemoryLimit,
            SynchronizationTimeout = TestWait.Bound,
        });
        await ListenFailure.ExplainChildAsync(child.OpenAsync().AsTask());

        return new IdentityApp(
            master,
            child,
            BuildServices(decorate is null ? child : decorate(child), configure, validator),
            BuildServices(master, configure, validator));
    }

    // One unit of work of the application, such as one web request: the stores are scoped.
    public IdentityScope NewScope() => new(_services.CreateAsyncScope());

    // A unit of work on the master, by another application server when the stores are on a child. The
    // node of the stores then waits for what it wrote, as an application does before it reads it there.
    public async Task<T> OnMasterAsync<T>(Func<IdentityScope, Task<T>> work)
    {
        T result;
        await using (var scope = new IdentityScope(_masterServices.CreateAsyncScope()))
        {
            result = await work(scope);
        }

        if (_child is not null)
        {
            await _child.WaitForPositionAsync(Database.Position);
        }

        return result;
    }

    public Task OnMasterAsync(Func<IdentityScope, Task> work) =>
        OnMasterAsync(async scope =>
        {
            await work(scope);
            return true;
        });

    // Stores a user in a unit of work of its own and returns its id.
    public Task<string> AddUserAsync(string userName) =>
        OnMasterAsync(async scope =>
        {
            var user = new AppUser { UserName = userName };
            Assert.True((await scope.Users.CreateAsync(user)).Succeeded);
            return user.Id;
        });

    // Stores a role in a unit of work of its own and returns its id.
    public Task<string> AddRoleAsync(string name) =>
        OnMasterAsync(async scope =>
        {
            var role = new AppRole(name);
            Assert.True((await scope.Roles.CreateAsync(role)).Succeeded);
            return role.Id;
        });

    // Another unit of work reads the user, changes it and saves it. Every copy read before is outdated then.
    public Task ChangeUserAsync(string userId) =>
        OnMasterAsync(async scope =>
        {
            var user = (await scope.Users.FindByIdAsync(userId))!;
            user.AccessFailedCount++;
            Assert.True((await scope.Users.UpdateAsync(user)).Succeeded);
        });

    // The version the stored user has now, which an application may take over into an outdated copy.
    public string? StoredStamp(string userId) => Database.Set<AppUser>().Get(userId)!.ConcurrencyStamp;

    // How many entities the database holds for one value of an index.
    public int Count(string entityName, string indexName, string value) =>
        Database.Set(entityName).Index(indexName).Find(IndexKey.Equal(value)).Count();

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        if (_child is not null)
        {
            await _masterServices.DisposeAsync();
            await _child.DisposeAsync();
        }

        await Database.DisposeAsync();
    }

    private static ServiceProvider BuildServices(
        ILatticeDatabase database,
        Action<IdentityOptions>? configure,
        IUserValidator<AppUser>? validator)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(database);

        // SignInManager takes the authentication schemes; a sign-in by password uses none of them.
        services.AddAuthentication();
        services
            .AddIdentityCore<AppUser>(options => configure?.Invoke(options))
            .AddRoles<AppRole>()
            .AddSignInManager()
            .AddLatticeStores();

        // Runs after the standard validator of Identity.
        if (validator is not null)
        {
            services.AddSingleton(validator);
        }

        return services.BuildServiceProvider();
    }
}
