using System.Diagnostics;
using System.Globalization;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Moltaro.Lattice.AspNet.Identity;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Fixture;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Options;

namespace Moltaro.Lattice.Measurements.Scenarios.Identity;

// The reads of the stores of ASP.NET Core Identity on the engine, with one caller. The stores are
// obtained as an application obtains them, from a service provider with AddIdentityCore, AddRoles and
// AddLatticeStores over a MemoryOnly master with the default declaration, and are called through the
// store interfaces of Identity. The users are loaded through the store: each user with its login and
// its membership, kept for the user object and written with it in one batch by CreateAsync.
//
// Each lookup is timed as ReadSeries says. Its managed bytes are those the calling thread allocates
// over a pass of its own, divided by its calls; every call has to complete on that thread, so a task
// that is not completed when the call returns ends the run. A filter over Users reads every user, so
// it has a short series of its own. The bytes of the engine are its own counters after a drain.
internal static class IdentityReadsScenario
{
    public const string Name = "identity-reads";

    private const int Users = 100_000;

    // The roles, of which each user has one, drawn with RoleSeed.
    private static readonly string[] Roles = ["Administrator", "Editor", "Author", "Reviewer", "Reader"];

    // The ids and stamps of the users, their roles, and the users the reads ask for.
    private const ulong UserSeed = 31;

    private const ulong RoleSeed = 37;

    private const ulong KeySeed = 41;

    // The calls whose allocations are counted, after the series of the same lookup.
    private const int CountedCalls = 100_000;

    // The filter over Users: the calls before its series, and the calls of its series.
    private const int FilterWarmUp = 2;

    private const int FilterCalls = 15;

    public static IReadOnlyList<string> Run()
    {
        using var database = (EngineDatabase)LatticeDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = LatticeSchema.Compile(LatticeIdentitySchema.CreateDescriptor<IdentityUser, IdentityRole>()),
        });

        database.OpenAsync().AsTask().GetAwaiter().GetResult();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ILatticeDatabase>(database);
        services
            .AddIdentityCore<IdentityUser>()
            .AddRoles<IdentityRole>()
            .AddLatticeStores();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IUserStore<IdentityUser>>();
        var roleStore = scope.ServiceProvider.GetRequiredService<IRoleStore<IdentityRole>>();

        foreach (var role in Roles)
        {
            Succeeded(roleStore.CreateAsync(new IdentityRole(role) { NormalizedName = role.ToUpperInvariant() }, CancellationToken.None), role);
        }

        var heapBefore = GC.GetTotalMemory(forceFullCollection: true);
        var loading = Stopwatch.StartNew();

        Load(store);
        loading.Stop();
        database.DrainRetired();

        var counters = database.Counters;
        var heapHeld = GC.GetTotalMemory(forceFullCollection: true) - heapBefore;

        // The users the reads ask for, the same draws for every lookup.
        var ids = new string[Users];
        var random = new FixtureRandom(UserSeed);

        for (var index = 0; index < Users; index++)
        {
            ids[index] = NewUser(index, random).Id;
        }

        // The indexes of the users, drawn from 0.
        var draws = ReadSeries.Keys(KeySeed, ReadSeries.Reads, Users).Select(key => (int)key - 1).ToArray();
        var drawnIds = draws.Select(drawn => ids[drawn]).ToArray();
        var drawnNames = draws.Select(drawn => UserName(drawn).ToUpperInvariant()).ToArray();
        var drawnLogins = draws.Select(drawn => ProviderKey(drawn)).ToArray();
        var read = ids.Select(id => Completed(store.FindByIdAsync(id, CancellationToken.None))!).ToArray();
        var drawnUsers = draws.Select(drawn => read[drawn]).ToArray();
        var logins = (IUserLoginStore<IdentityUser>)store;
        var roles = (IUserRoleStore<IdentityUser>)store;
        var queryable = (IQueryableUserStore<IdentityUser>)store;

        Func<int, Task<IdentityUser?>> byId = call => store.FindByIdAsync(drawnIds[call], CancellationToken.None);
        Func<int, Task<IdentityUser?>> byName = call => store.FindByNameAsync(drawnNames[call], CancellationToken.None);
        Func<int, Task<IdentityUser?>> byLogin = call => logins.FindByLoginAsync("github", drawnLogins[call], CancellationToken.None);
        Func<int, Task<IList<string>>> rolesOf = call => roles.GetRolesAsync(drawnUsers[call], CancellationToken.None);

        return
        [
            $"Data: {ReadSeries.Number(Users)} users, each with a user name, an e-mail, one external login and one of {Roles.Length} roles ({string.Join(", ", Roles)}), nothing else; ids, security stamps and concurrency stamps drawn as GUIDs with seed {UserSeed}, roles drawn with seed {RoleSeed}",
            $"Database: the engine, MemoryOnly, the default declaration of LatticeIdentitySchema for IdentityUser and IdentityRole; the stores from AddIdentityCore, AddRoles and AddLatticeStores, called through the store interfaces in one scope",
            $"Load: {ReadSeries.Number(Users)} users through the store, each with its login and its membership in one batch of CreateAsync, in {ReadSeries.Seconds(loading.Elapsed)} s",
            "",
            .. EngineBytes(counters, heapHeld),
            "",
            ReadSeries.Described($"users drawn from 1 to {ReadSeries.Number(Users)} with seed {KeySeed}"),
            $"Managed bytes: those GC.GetAllocatedBytesForCurrentThread counts over {ReadSeries.Number(CountedCalls)} further calls of the first draws, divided by the calls; every call completed on the calling thread, or the run ends",
            "",
            Lookup("FindByIdAsync, by the id", byId),
            Lookup("FindByNameAsync, by the normalized user name", byName),
            Lookup("FindByLoginAsync, by the provider and its key", byLogin),
            Lookup("GetRolesAsync, of a user object read beforehand", rolesOf),
            "",
            Filter(queryable, draws),
        ];
    }

    // Every user through the store: the login and the membership are kept for the user object, and
    // CreateAsync writes the three in one batch.
    private static void Load(IUserStore<IdentityUser> store)
    {
        var logins = (IUserLoginStore<IdentityUser>)store;
        var roles = (IUserRoleStore<IdentityUser>)store;
        var random = new FixtureRandom(UserSeed);
        var roleRandom = new FixtureRandom(RoleSeed);

        for (var index = 0; index < Users; index++)
        {
            var user = NewUser(index, random);

            logins.AddLoginAsync(user, new UserLoginInfo("github", ProviderKey(index), "GitHub"), CancellationToken.None).GetAwaiter().GetResult();
            roles.AddToRoleAsync(user, Roles[roleRandom.Below(Roles.Length)].ToUpperInvariant(), CancellationToken.None).GetAwaiter().GetResult();

            Succeeded(store.CreateAsync(user, CancellationToken.None), user.UserName!);
        }
    }

    // The user of an index, with the next three GUIDs of the generator as its id and its stamps, and the
    // name and e-mail normalized as UserManager normalizes them by default.
    private static IdentityUser NewUser(int index, FixtureRandom random)
    {
        var name = UserName(index);
        var email = Email(index);

        return new IdentityUser
        {
            Id = NewGuid(random),
            SecurityStamp = NewGuid(random),
            ConcurrencyStamp = NewGuid(random),
            UserName = name,
            NormalizedUserName = name.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
        };
    }

    private static string NewGuid(FixtureRandom random)
    {
        Span<byte> bytes = stackalloc byte[16];

        BitConverter.TryWriteBytes(bytes, random.Next());
        BitConverter.TryWriteBytes(bytes[8..], random.Next());

        return new Guid(bytes).ToString();
    }

    private static string UserName(int index) => $"user{index:D6}";

    private static string Email(int index) => $"user{index:D6}@example.org";

    // A numeric key of eight digits, as a provider gives one.
    private static string ProviderKey(int index) => (10_000_000 + index).ToString(CultureInfo.InvariantCulture);

    // The arena after a drain, the primary index and the root entries, per user; and the managed heap the
    // load left, after full collections.
    private static IEnumerable<string> EngineBytes(EngineCounters counters, long heapHeld)
    {
        var arena = counters.Arena;

        yield return $"Engine bytes per user, after the load and a drain: the counters of the whole database divided by the {ReadSeries.Number(Users)} users, so each user with its login, its membership and their entries in the indexes of the declaration, and the {Roles.Length} roles beside them";
        yield return $"  arena: live {PerUser(arena.LiveBytes)}, class slack {PerUser(arena.ClassSlackBytes)}, retained {PerUser(arena.LiveBytes + arena.ClassSlackBytes)} bytes per user; capacity {ReadSeries.Number((long)arena.Segments * new ArenaOptions().SegmentSize)} bytes in {arena.Segments} segments";
        yield return $"  primary index: {PerUser(counters.PrimaryIndexBytes)} bytes per user (the counter PrimaryIndexBytes, the tables of every entity type); root entries: {ReadSeries.Number(counters.RootEntries)}";
        yield return $"  managed heap held: {PerUser(heapHeld)} bytes per user, GC.GetTotalMemory after full collections before the first user and after the last, with the service provider, the scope and the roles there before; it includes what the engine keeps in managed memory, which may be some of the counters above, so the figures are not added";
    }

    // The time of one call over a series, and its managed bytes over a pass of its own.
    private static string Lookup<T>(string title, Func<int, Task<T>> call)
        where T : class?
    {
        var line = ReadSeries.Run(title, count => Time(call, count), writer: null);
        var before = GC.GetAllocatedBytesForCurrentThread();

        for (var index = 0; index < CountedCalls; index++)
        {
            Found(call(index), index);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        return $"{line}; managed {PerCall(allocated, CountedCalls)} bytes per call";
    }

    private static long[] Time<T>(Func<int, Task<T>> call, int count)
        where T : class?
    {
        var times = new long[count];

        for (var index = 0; index < count; index++)
        {
            var started = Stopwatch.GetTimestamp();
            var task = call(index);

            times[index] = Stopwatch.GetTimestamp() - started;
            Found(task, index);
        }

        return times;
    }

    // A filter over Users by the e-mail, a field without an index: it matches one user and reads every user.
    private static string Filter(IQueryableUserStore<IdentityUser> store, int[] draws)
    {
        var times = new List<TimeSpan>();
        var allocated = 0L;

        for (var call = 0; call < FilterWarmUp + FilterCalls; call++)
        {
            var email = Email(draws[call]);
            var before = GC.GetTotalAllocatedBytes(precise: true);
            var started = Stopwatch.GetTimestamp();
            var matches = store.Users.Where(user => user.Email == email).ToList();
            var time = Stopwatch.GetElapsedTime(started);

            if (matches.Count != 1)
            {
                throw new InvalidOperationException($"The filter by {email} found {matches.Count} users.");
            }

            if (call >= FilterWarmUp)
            {
                times.Add(time);
                allocated += GC.GetTotalAllocatedBytes(precise: true) - before;
            }
        }

        times.Sort();

        return $"Users.Where(user => user.Email == email).ToList(), by the e-mail of a user drawn as above, which no index holds: "
            + $"{FilterCalls} calls after {FilterWarmUp}, each timed alone; min {Milliseconds(times[0])} ms, median {Milliseconds(times[FilterCalls / 2])} ms, max {Milliseconds(times[^1])} ms; "
            + $"managed {ReadSeries.Number(allocated / FilterCalls)} bytes per call, GC.GetTotalAllocatedBytes(precise: true) of every thread, with nothing else running";
    }

    // A lookup that found nothing, or a task the call did not complete on the calling thread, ends the run.
    private static void Found<T>(Task<T> task, int call)
        where T : class?
    {
        if (Completed(task) is null)
        {
            throw new InvalidOperationException($"Call {call} found nothing.");
        }
    }

    private static T Completed<T>(Task<T> task)
    {
        if (!task.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException("A call of the store did not complete on the calling thread; its managed bytes cannot be counted there.");
        }

        return task.Result;
    }

    // A write of the load, which may complete on another thread.
    private static void Succeeded(Task<IdentityResult> write, string name)
    {
        var result = write.GetAwaiter().GetResult();

        if (!result.Succeeded)
        {
            throw new InvalidOperationException($"{name} was not stored: {string.Join(", ", result.Errors.Select(error => error.Code))}.");
        }
    }

    private static string PerUser(long bytes) => ((double)bytes / Users).ToString("F2", CultureInfo.InvariantCulture);

    private static string PerCall(long bytes, int calls) => ((double)bytes / calls).ToString("F1", CultureInfo.InvariantCulture);

    private static string Milliseconds(TimeSpan time) => time.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture);
}
