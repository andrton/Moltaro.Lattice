using Moltaro.Lattice.TestSupport.Concurrency;

namespace Moltaro.Lattice.DependencyInjection.Tests;

internal sealed class User
{
    public long Id { get; set; }

    public string Name { get; set; } = "";
}

// An application service that gets the database from the container.
internal sealed class UserDirectory(ILatticeDatabase database)
{
    public async ValueTask AddAsync(long id, string name) => await database.Set<User>().InsertAsync(new User { Id = id, Name = name });

    public string? NameOf(long id) => database.Set<User>().Get(id)?.Name;
}

internal static class TestApp
{
    public static readonly LatticeSchema Schema = LatticeSchema.Compile("""
        {
          "SchemaVersion": 1,
          "EntityTypes": [
            {
              "Id": 1,
              "Name": "User",
              "ClrType": "Moltaro.Lattice.DependencyInjection.Tests.User",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Name", "Type": "String" }
              ],
              "PrimaryKey": [1]
            }
          ]
        }
        """);

    public static LatticeDatabaseOptions MasterOptions(Uri? listenUri = null) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        Schema = Schema,
        ListenUri = listenUri,
    };

    // A child of the master at the address. The wait of a write it forwards for its application has the
    // patience of a test (TestWait): a test expects it to end, and a busy machine can hold a child behind
    // for longer than the default of the options.
    public static LatticeDatabaseOptions ChildOptions(Uri masterUri) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        Role = LatticeRoleEnum.Child,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        MasterUri = masterUri,
        SynchronizationTimeout = TestWait.Bound,
    };

    // An application with one Lattice database, the way an application sets it up.
    public static IHost BuildApp(LatticeDatabaseOptions options, Action<IServiceCollection>? configure = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(settings: null);
        builder.Services.AddLattice(options);
        builder.Services.AddSingleton<UserDirectory>();
        configure?.Invoke(builder.Services);
        return builder.Build();
    }
}
