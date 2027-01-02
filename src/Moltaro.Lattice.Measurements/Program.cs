using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Moltaro.Lattice.Measurements.Host;
using Moltaro.Lattice.Measurements.Manifests;
using Moltaro.Lattice.Measurements.Node.Driver;
using Moltaro.Lattice.Measurements.Node.Runs;
using Moltaro.Lattice.Measurements.Scenarios.Children;
using Moltaro.Lattice.Measurements.Scenarios.Collections;
using Moltaro.Lattice.Measurements.Scenarios.Data;
using Moltaro.Lattice.Measurements.Scenarios.Dictionaries;
using Moltaro.Lattice.Measurements.Scenarios.Footprint;
using Moltaro.Lattice.Measurements.Scenarios.Identity;
using Moltaro.Lattice.Measurements.Scenarios.Indexes;
using Moltaro.Lattice.Measurements.Scenarios.Indexes.Members;
using Moltaro.Lattice.Measurements.Scenarios.Persistence;
using Moltaro.Lattice.Measurements.Scenarios.Reads;
using Moltaro.Lattice.Measurements.Scenarios.Remote;
using Moltaro.Lattice.Measurements.Scenarios.StorageChurn;
using Moltaro.Lattice.Measurements.Scenarios.Writes;

// The measurement program of the engine (docs/work/epic-1/test-lanes.md). It is started by
// hand, from src, with the name of a scenario and the name of the manifest the run is made under:
//
//   dotnet run -c Release --project Moltaro.Lattice.Measurements -- root-bytes development
//
// It writes the report of the run, the manifest included, to the console and to a file under
// .local/measurements in the current directory: from src, that is src/.local, which Git ignores,
// because raw output is never committed. Exit code 0 is a completed run, 2 a command line it does
// not understand.
//
// The scenarios of a catalog of products with indexes over the members of their collections, index-members-load, -search, -writes,
// -batches and -reserve, also take the number of products, 50,000 when it is left out, and index-members-batches after it the
// sizes of its batches, a fiftieth and a fifth of the products when left out:
//
//   dotnet run -c Release --project Moltaro.Lattice.Measurements -- index-members-batches development 50000 1000 10000
//
// The single-node runs of the gates have a command of their own, which drives containers from the host
// (NodeDriver) and writes under .local/node:
//
//   dotnet run -c Release --project Moltaro.Lattice.Measurements -- single-node <gate|smoke> <manifest> [--release-figures]
//
// Their figures are printed as withheld unless --release-figures is given to a gate run. A manifest the
// driver does not allow (NodeDriver.Refusal) is refused with exit code 2; every other failure of a run
// ends with exit code 1. Inside a container the program runs as a node (NodeProgram).
const string Usage = "Usage: Moltaro.Lattice.Measurements <scenario> <manifest> [scenario arguments], " +
    "or Moltaro.Lattice.Measurements single-node <gate|smoke> <manifest> [--release-figures]";

// A child in a process of its own, which the scenario following-children starts (RemoteChild).
if (args is [RemoteChild.Mode, var masterUri])
{
    return RemoteChild.Serve(new Uri(masterUri));
}

// A child in a process of its own that forwards writes, which the scenario forwarding-costs starts
// (RemoteForwarder).
if (args is [RemoteForwarder.Mode, var forwardTo, var writes])
{
    return RemoteForwarder.Serve(new Uri(forwardTo), int.Parse(writes, CultureInfo.InvariantCulture));
}

// A child in a process of its own that forwards as much as it can, which the scenario forwarding-held starts
// (SaturatingForwarder).
if (args is [SaturatingForwarder.Mode, var saturated, var index])
{
    return SaturatingForwarder.Serve(new Uri(saturated), int.Parse(index, CultureInfo.InvariantCulture));
}

// A node of the single-node runs, in its container.
if (args is [NodeProgram.Mode, .. var nodeArguments])
{
    return await NodeProgram.RunAsync(nodeArguments);
}

if (args is ["single-node", var runKind, var runManifest, .. var runFlags])
{
    NodeRunKindEnum? kind = runKind switch
    {
        "gate" => NodeRunKindEnum.Gate,
        "smoke" => NodeRunKindEnum.Smoke,
        _ => null,
    };
    var single = RunManifest.Find(runManifest);

    if (kind is null || single is null || runFlags is not ([] or ["--release-figures"]))
    {
        return Refuse($"{Usage}. Manifests: {string.Join(", ", RunManifest.Available())}.");
    }

    using var stop = new CancellationTokenSource();

    Console.CancelKeyPress += (_, press) =>
    {
        press.Cancel = true;
        stop.Cancel();
    };

    IReadOnlyList<string> nodeReport;

    try
    {
        nodeReport = await NodeDriver.RunAsync(single, kind.Value, runFlags is ["--release-figures"], stop.Token);
    }
    catch (RunRefusedException refusal)
    {
        return Refuse(refusal.Message);
    }
    catch (Exception failure)
    {
        // Every other failure of the driver, a cancellation and a failure inside a run included, ends the
        // invocation with its message.
        Console.Error.WriteLine($"{failure.GetType().Name}: {failure.Message}");

        return 1;
    }

    foreach (var line in nodeReport)
    {
        Console.WriteLine(line);
    }

    return 0;
}

if (args.Length < 2)
{
    return Refuse(Usage);
}

var (scenario, manifestName) = (args[0], args[1]);
var manifest = RunManifest.Find(manifestName);

if (manifest is null)
{
    return Refuse($"There is no manifest {manifestName}. Manifests: {string.Join(", ", RunManifest.Available())}.");
}

bool churn = scenario is BudgetChurnScenario.Plan or BudgetChurnScenario.Preflight or BudgetChurnScenario.Control or BudgetChurnScenario.Tight;
bool timed = scenario is BudgetChurnScenario.Control or BudgetChurnScenario.Tight;
bool reload = scenario is ChildReloadScenario.Name or ChildReloadPressureScenario.Name;
bool members = scenario is MembersLoadScenario.Name or MembersSearchScenario.Name or MembersWritesScenario.Name or MembersBatchesScenario.Name or MembersReserveScenario.Name;
int arguments = reload || scenario == BudgetChurnScenario.Tight ? 3 : 2;
if (args.Length != arguments && !members)
{
    return Refuse($"{Usage}. Tight churn also takes a preset path, and {ChildReloadScenario.Name} and {ChildReloadPressureScenario.Name} the number of users.");
}

var products = ProductCatalog.Count;
int[] batches = [products / 50, products / 5];
if (members && !TakeProducts(args[2..], scenario == MembersBatchesScenario.Name, ref products, ref batches))
{
    return Refuse($"{scenario} takes the number of products, at least 1,000, and {MembersBatchesScenario.Name} after it the sizes of its batches, each at most that number.");
}

var userCount = 0;
if (reload && !(int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out userCount) && userCount > 0))
{
    return Refuse($"{scenario} takes the number of users, a positive whole number.");
}

if (timed && !MatchesDevelopmentFive(manifestName))
{
    return Refuse("The S24 timing lanes require Release, the development-5 manifest, Windows x64 build 26300, .NET 10.0.15 and process affinity 0xFF.");
}

// Before the scenario, which may run for long while the tree changes. Not awaited: a scenario runs on the main thread,
// and after an await it would hold a thread of the pool.
var source = SourceTree.DescribeAsync(CancellationToken.None).GetAwaiter().GetResult();

IReadOnlyList<string>? results = scenario switch
{
    RootBytesScenario.Name => RootBytesScenario.Run(),
    ReadByKeyScenario.Name => ReadByKeyScenario.Run(),
    ViewByKeyScenario.Name => ViewByKeyScenario.Run(),
    ReadByTextKeyScenario.Name => ReadByTextKeyScenario.Run(),
    ReadByKeyThreadsScenario.Name => ReadByKeyThreadsScenario.Run(),
    PrimaryIndexScenario.Name => PrimaryIndexScenario.Run(),
    EnumerateScenario.Name => EnumerateScenario.Run(),
    WriteCallersScenario.Name => WriteCallersScenario.Run(),
    LargeWritesScenario.Name => LargeWritesScenario.Run(),
    ChildLoadScenario.Name => ChildLoadScenario.Run(),
    ChildUnderWritesScenario.Name => ChildUnderWritesScenario.Run(),
    ChildReturnScenario.Name => ChildReturnScenario.Run(),
    ChildReloadScenario.Name => ChildReloadScenario.Run(userCount),
    ChildReloadPressureScenario.Name => ChildReloadPressureScenario.Run(userCount),
    FollowingChildrenScenario.Name => FollowingChildrenScenario.Run(defaultLimit: false),
    FollowingChildrenScenario.DefaultLimitName => FollowingChildrenScenario.Run(defaultLimit: true),
    LargeWriteChildScenario.Name => LargeWriteChildScenario.Run(),
    ReadersBesideChildScenario.Name => ReadersBesideChildScenario.Run(),
    ClockWaitersScenario.Name => ClockWaitersScenario.Run(),
    ForwardingScenario.Name => ForwardingScenario.Run(),
    ForwardingCostsScenario.Name => ForwardingCostsScenario.Run(),
    ForwardingHeldScenario.Name => ForwardingHeldScenario.Run(),
    QueuedBurstScenario.Name => QueuedBurstScenario.Run(),
    DictionaryReadsScenario.Name => DictionaryReadsScenario.Run(),
    DictionaryWritesScenario.Name => DictionaryWritesScenario.Run(),
    DictionaryMemoryScenario.Name => DictionaryMemoryScenario.Run(),
    DictionaryChildScenario.Name => DictionaryChildScenario.Run(),
    IndexSearchScenario.Name => IndexSearchScenario.Run(),
    IndexSearchPartsScenario.Name => IndexSearchPartsScenario.Run(),
    IndexSearchSetsScenario.Name => IndexSearchSetsScenario.Run(),
    IndexSearchConditionsScenario.Name => IndexSearchConditionsScenario.Run(),
    NestedIndexReadScenario.Name => NestedIndexReadScenario.Run(associative: false),
    NestedIndexReadScenario.CollectionName => NestedIndexReadScenario.Run(associative: true),
    MapLookupScenario.Name => MapLookupScenario.Run(),
    IndexWritesScenario.Name => IndexWritesScenario.Run(),
    MembersLoadScenario.Name => MembersLoadScenario.Run(products),
    MembersSearchScenario.Name => MembersSearchScenario.Run(products),
    MembersWritesScenario.Name => MembersWritesScenario.Run(products),
    MembersBatchesScenario.Name => MembersBatchesScenario.Run(products, batches),
    MembersReserveScenario.Name => MembersReserveScenario.Run(products),
    MembersConditionsScenario.Name => MembersConditionsScenario.Run(),
    MembersRejectedScenario.Name => MembersRejectedScenario.Run(),
    MembersLargeWritesScenario.Name => MembersLargeWritesScenario.Run(),
    ReadByUniqueKeyScenario.Name => ReadByUniqueKeyScenario.Run(),
    IndexReadByKeyScenario.Name => IndexReadByKeyScenario.Run(),
    IndexBuildScenario.Name => IndexBuildScenario.Run(),
    IndexLongTextScenario.Name => IndexLongTextScenario.Run(),
    IndexLeavesScenario.Name => await IndexLeavesScenario.RunAsync(),
    UniqueWritesScenario.Name => UniqueWritesScenario.Run(),
    BatchWritesScenario.Name => BatchWritesScenario.Run(),
    ReadsBesideBatchesScenario.Name => ReadsBesideBatchesScenario.Run(),
    ReadsUnderLeadershipsScenario.Name => await ReadsUnderLeadershipsScenario.RunAsync(),
    FullFormUsersScenario.Name => FullFormUsersScenario.Run(),
    DurableReopenScenario.Name => await DurableReopenScenario.RunAsync(),
    DurableReopenGraphsScenario.Name => await DurableReopenGraphsScenario.RunAsync(),
    DurableWriteScenario.Name => await DurableWriteScenario.RunAsync(),
    DurableSizesScenario.CommitsName => await DurableSizesScenario.RunCommitsAsync(),
    DurableSizesScenario.SavesName => await DurableSizesScenario.RunSavesAsync(),
    ChurnScenario.Name => await ChurnScenario.RunAsync(maintenance: true),
    ChurnScenario.OffName => await ChurnScenario.RunAsync(maintenance: false),
    IdentityReadsScenario.Name => IdentityReadsScenario.Run(),
    _ when churn => await BudgetChurnScenario.RunAsync(scenario, arguments == 3 ? args[2] : null),
    _ => null,
};

if (results is null)
{
    return Refuse($"There is no scenario {scenario}. Scenarios: {RootBytesScenario.Name}, {ReadByKeyScenario.Name}, {ViewByKeyScenario.Name}, {ReadByTextKeyScenario.Name}, {ReadByKeyThreadsScenario.Name}, {PrimaryIndexScenario.Name}, {EnumerateScenario.Name}, {WriteCallersScenario.Name}, {LargeWritesScenario.Name}, {ChildLoadScenario.Name}, {ChildUnderWritesScenario.Name}, {ChildReturnScenario.Name}, {ChildReloadScenario.Name}, {ChildReloadPressureScenario.Name}, {FollowingChildrenScenario.Name}, {FollowingChildrenScenario.DefaultLimitName}, {LargeWriteChildScenario.Name}, {ReadersBesideChildScenario.Name}, {ClockWaitersScenario.Name}, {ForwardingScenario.Name}, {ForwardingCostsScenario.Name}, {ForwardingHeldScenario.Name}, {QueuedBurstScenario.Name}, {DictionaryReadsScenario.Name}, {DictionaryWritesScenario.Name}, {DictionaryMemoryScenario.Name}, {DictionaryChildScenario.Name}, {IndexSearchScenario.Name}, {IndexSearchPartsScenario.Name}, {IndexSearchSetsScenario.Name}, {IndexSearchConditionsScenario.Name}, {IndexWritesScenario.Name}, {MembersLoadScenario.Name}, {MembersSearchScenario.Name}, {MembersWritesScenario.Name}, {MembersBatchesScenario.Name}, {MembersReserveScenario.Name}, {MembersConditionsScenario.Name}, {MembersRejectedScenario.Name}, {MembersLargeWritesScenario.Name}, {ReadByUniqueKeyScenario.Name}, {IndexReadByKeyScenario.Name}, {IndexBuildScenario.Name}, {IndexLongTextScenario.Name}, {IndexLeavesScenario.Name}, {UniqueWritesScenario.Name}, {BatchWritesScenario.Name}, {ReadsBesideBatchesScenario.Name}, {ReadsUnderLeadershipsScenario.Name}, {FullFormUsersScenario.Name}, {DurableReopenScenario.Name}, {DurableReopenGraphsScenario.Name}, {DurableWriteScenario.Name}, {DurableSizesScenario.CommitsName}, {DurableSizesScenario.SavesName}, {NestedIndexReadScenario.Name}, {NestedIndexReadScenario.CollectionName}, {MapLookupScenario.Name}, {ChurnScenario.Name}, {ChurnScenario.OffName}, {IdentityReadsScenario.Name}, {BudgetChurnScenario.Plan}, {BudgetChurnScenario.Preflight}, {BudgetChurnScenario.Control}, {BudgetChurnScenario.Tight}.");
}

var finished = DateTimeOffset.UtcNow;
List<string> report =
[
    $"Scenario {scenario}, manifest {manifest.Name}, finished {finished.ToString("u", CultureInfo.InvariantCulture)}",
    $"Observed: {RuntimeInformation.FrameworkDescription}, {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}, {Environment.ProcessorCount} logical processors",
    .. source,
    "",
    .. results,
    "",
    $"Manifest {manifest.Name}:",
    manifest.Text.TrimEnd(),
];

var folder = Path.Combine(".local", "measurements");
var file = Path.Combine(folder, $"{scenario}-{finished.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.txt");

Directory.CreateDirectory(folder);
File.WriteAllLines(file, report);

foreach (var line in report)
{
    Console.WriteLine(line);
}

Console.WriteLine();
Console.WriteLine($"Written to {file}.");

return 0;

static int Refuse(string message)
{
    Console.Error.WriteLine(message);

    return 2;
}

// The products of a catalog and the sizes of the batches, from the arguments given; those left out follow the products.
static bool TakeProducts(string[] given, bool takesBatches, ref int products, ref int[] batches)
{
    var numbers = new List<int>();

    foreach (var text in given)
    {
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number == 0)
        {
            return false;
        }

        numbers.Add(number);
    }

    if (numbers.Count > 0)
    {
        products = numbers[0];
    }

    batches = numbers.Count > 1 ? [.. numbers.Skip(1)] : [products / 50, products / 5];

    return products >= 1_000 && (numbers.Count <= 1 || takesBatches) && batches.Max() <= products;
}

static bool MatchesDevelopmentFive(string manifest)
{
#if DEBUG
    return false;
#else
    if (manifest != "development-5" || !OperatingSystem.IsWindows() ||
        RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
        Environment.OSVersion.Version.Build != 26300 || Environment.Version != new Version(10, 0, 15))
    {
        return false;
    }

    using var process = Process.GetCurrentProcess();
    return process.ProcessorAffinity == 0xFF;
#endif
}
