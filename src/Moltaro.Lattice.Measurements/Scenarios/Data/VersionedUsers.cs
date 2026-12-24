using System.Diagnostics;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Options;

namespace Moltaro.Lattice.Measurements.Scenarios.Data;

// The users of UserDatabase with a version (LatticeEntityType.Version): the 100,000 users of the scalar form,
// copied by name into a schema whose User declares a field Version of the type of the property Version of
// TUser, with TUser as its class, and inserted by name into the engine, MemoryOnly or over a store. Each user keeps the
// version its last write wrote back, so a caller that replaces users of its own gives the current version.
internal sealed class VersionedUsers<TUser> : IDisposable
    where TUser : class
{
    private readonly ILatticeDatabase _database;

    private readonly List<LatticeRecord> _users;

    private VersionedUsers(ILatticeDatabase database, List<LatticeRecord> users, string loaded)
    {
        _database = database;
        _users = users;
        Loaded = loaded;
        ByName = database.Set("User");
        ByClass = database.Set<TUser>();
    }

    public ILatticeSet ByName { get; }

    public ILatticeSet<TUser> ByClass { get; }

    public LatticeSchema Schema => _database.Schema;

    public int Count => _users.Count;

    // The line of a report that says what was loaded, with which version, and how long it took.
    public string Loaded { get; }

    // With a store the master is Durable, and Dispose leaves the users in the base of the store.
    public static VersionedUsers<TUser> Load(ILatticePersistenceProvider? store = null)
    {
        var form = typeof(TUser).GetProperty("Version")!.PropertyType == typeof(long) ? "Int64" : "String";
        var scalar = LatticeSchema.Compile(ReferenceFixture.ScalarSchemaJson(unique: false));
        var json = FixtureVariants.WithVersion(FixtureVariants.WithClass(ReferenceFixture.ScalarSchemaJson(unique: false), "User", typeof(TUser)), form);
        var schema = LatticeSchema.Compile(json);
        var users = ReferenceFixture.Generate(scalar).Where(record => record.EntityType.Name == "User").Select(user => FixtureVariants.CopyInto(schema, user)).ToList();

        var options = new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = store is null ? LatticePersistenceModeEnum.MemoryOnly : LatticePersistenceModeEnum.Durable,
            PersistenceProvider = store,
            Schema = schema,
        };
        var database = LatticeDatabase.Create(options);

        database.OpenAsync().AsTask().GetAwaiter().GetResult();

        var byName = database.Set("User");
        var loading = Stopwatch.StartNew();

        foreach (var user in users)
        {
            byName.InsertAsync(user).AsTask().GetAwaiter().GetResult();
        }

        loading.Stop();

        return new VersionedUsers<TUser>(
            database,
            users,
            $"Users with an {form} version: the scalar form without its Unique marks, User with a field Version of type {form} as its version; {ReadSeries.Number(users.Count)} users inserted by name in {ReadSeries.Seconds(loading.Elapsed)} s");
    }

    // Replaces the users of the caller with the values and the version they hold, one after the other, as
    // WriteCallersScenario.Replacer replaces the users of UserDatabase.
    public Func<int> Replacer(int caller, int callers)
    {
        var next = caller;

        return () =>
        {
            ByName.ReplaceAsync(_users[next % _users.Count]).AsTask().GetAwaiter().GetResult();
            next += callers;

            return 1;
        };
    }

    public void Dispose() => _database.Dispose();
}
