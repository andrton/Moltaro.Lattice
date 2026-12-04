using System.Globalization;
using Moltaro.Lattice.Measurements.Footprint;
using Moltaro.Lattice.Measurements.Host;
using Moltaro.Lattice.Measurements.Machine;
using Moltaro.Lattice.Measurements.Manifests;
using Moltaro.Lattice.Measurements.Node.Reports;
using Moltaro.Lattice.Measurements.Node.Runs;
using Moltaro.Lattice.Measurements.Reference;
using Moltaro.Lattice.Measurements.Report;
using Moltaro.Lattice.Measurements.Sides;

namespace Moltaro.Lattice.Measurements.Node.Driver;

// The driver of the single-node runs, on the host: it reads the manifest, publishes the program for
// linux-x64, builds the image of the node tagged with the commit on the local base image, checks the
// machine before a gate run, runs every side in a container of its own with the manifest's limits, one
// container at a time, and collects the reports from a folder under .local mounted into each. It issues
// no read and no write itself. It runs from src, where the project of the program and .local are.
//
// The order of a run is the manifest's: the memory runs, a round at a time, each round the engine, then
// the String variant, then the Utf8 variant of the reference; then the latency runs of the engine; then
// the scaling in one container. The early figure of G2 for a class is the run with the largest p99. A
// smoke run takes the manifest's limits, settings of the garbage collector and rates, but one memory run,
// one latency run and one round of the scaling, all short, and never prints a figure.
internal static class NodeDriver
{
    // The label every container of the runs carries, by which the check of the machine tells them from
    // foreign ones.
    public const string RunLabel = "moltaro.lattice.node";

    // The image the node is built on. It is present locally and never pulled.
    private const string BaseImage = "mcr.microsoft.com/dotnet/aspnet:10.0";

    // The name of the node's image; its tag is the commit it was built from.
    private const string ImageName = "moltaro-lattice-node";

    // What a container is given beyond the time its run is set to take, to load and settle the fixture,
    // before the driver ends it as hung. Loading takes well under a minute on the reference machine.
    private static readonly TimeSpan LoadAllowance = TimeSpan.FromMinutes(15);

    // The sides of the memory gate, in the order of a round.
    private static readonly string[] Sides = [EngineSide.SideName, nameof(TextVariantEnum.String), nameof(TextVariantEnum.Utf8)];

    // Why a run of the kind given cannot start under the manifest, or null when the manifest allows it. A
    // gate run is refused under a manifest that does not state every setting of NodeSettings, the virtual
    // machine, the limits of the container, the thresholds of the check of the machine and the load among
    // them, or that the owner has not approved; a smoke run under one that does not state the limits.
    public static string? Refusal(RunManifest manifest, NodeRunKindEnum kind)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        if (kind == NodeRunKindEnum.Smoke)
        {
            return NodeSettings.ReadLimits(manifest, out var limitsMissing) is null
                ? $"The manifest {manifest.Name} does not state {limitsMissing}; a smoke run needs the limits of the node's container."
                : null;
        }

        var settings = NodeSettings.Read(manifest, out var missing);

        if (settings is null)
        {
            return $"The manifest {manifest.Name} does not state {missing}; a gate run needs every setting of the single-node runs.";
        }

        return settings.Approved ? null : $"The owner has not approved the manifest {manifest.Name}; a gate run needs the approval it records.";
    }

    // Why a gate run cannot use the image of the node, or null when it can: the base image present on the
    // machine has to be the one whose Id the manifest records, and the working tree has to be committed,
    // so that the tag of the image names what it holds.
    public static string? ImageRefusal(NodeSettings settings, string baseImageId, bool dirty) => throw new NotSupportedException();

    // The arguments of docker that run one node of the image given with the manifest's limits: --cpus,
    // --memory and --memory-swap from the limits, the settings of the garbage collector as variables of the
    // environment, the folder given mounted for the report, the label of this run, then the image and the
    // arguments of the program inside it.
    public static IReadOnlyList<string> RunArguments(NodeSettings settings, string image, string reportFolder,
        IReadOnlyList<string> programArguments)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(reportFolder);
        ArgumentNullException.ThrowIfNull(programArguments);

        var arguments = new List<string>
        {
            "run",
            "--rm",
            "--pull",
            "never",
            "--cpus",
            settings.Limits.Cpus.ToString(CultureInfo.InvariantCulture),
            "--memory",
            settings.Limits.MemoryBytes.ToString(CultureInfo.InvariantCulture),
            "--memory-swap",
            settings.Limits.MemorySwapBytes.ToString(CultureInfo.InvariantCulture),
            "--label",
            RunLabel,
            "--volume",
            $"{reportFolder}:{NodeProgram.ReportMount}",
        };

        foreach (var (name, value) in settings.GcSettings.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            arguments.Add("--env");
            arguments.Add($"{name}={value}");
        }

        arguments.Add(image);
        arguments.AddRange(programArguments);

        return arguments;
    }

    // The report of the runs of the kind given. Figures are printed only for a gate run whose figures
    // were released; a smoke run never prints one.
    public static IReadOnlyList<string> Report(GateResults results, NodeRunKindEnum kind, bool releaseFigures) =>
        GateReport.Render(results, releaseFigures && kind == NodeRunKindEnum.Gate);

    // Makes the runs of the kind given under the manifest, which Refusal allows, and returns the report.
    // The report and every report of a node are written into a folder of their own under
    // .local/node/reports. A run that fails, or that a container does not complete in its time, fails the
    // whole invocation: a figure is never reported from part of the runs.
    public static async Task<IReadOnlyList<string>> RunAsync(RunManifest manifest, NodeRunKindEnum kind, bool releaseFigures,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var settings = NodeSettings.Read(manifest, out var missing)
            ?? throw new InvalidOperationException($"The manifest {manifest.Name} does not state {missing}; the driver takes the settings of every run from it.");

        if (kind == NodeRunKindEnum.Smoke)
        {
            settings = Smoke(settings);
        }

        var image = await BuildImageAsync(cancellationToken);
        var folder = Path.GetFullPath(Path.Combine(".local", "node", "reports", DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)));
        MachineVerdict? machine = null;

        Directory.CreateDirectory(folder);

        if (kind == NodeRunKindEnum.Gate)
        {
            var readings = await HostReadings.ReadAsync(settings.Thresholds, image, cancellationToken);

            // One node runs at a time, so the limits the machine has to hold are those of one container.
            machine = MachineCheck.Decide(readings, settings.Thresholds, settings.Limits.MemoryBytes);

            if (!machine.Admitted)
            {
                return Finish(folder, Report(new GateResults(manifest.Name, manifest.Text, image, [machine], [], [], [], []), kind, releaseFigures));
            }
        }

        var footprints = new List<SideFootprint>();
        var totals = new List<(string Side, FootprintPhaseEnum Phase, ProcessTotals Totals)>();

        for (var round = 1; round <= settings.MemoryRuns; round++)
        {
            foreach (var side in Sides)
            {
                var file = $"memory-{round}-{side}.json";

                await RunNodeAsync(settings, image, folder, NodeProgram.MemoryArguments(side, file), TimeSpan.Zero, cancellationToken);

                var report = NodeJson.Read<MemoryReport>(Path.Combine(folder, file));

                foreach (var point in report.Points)
                {
                    footprints.Add(point.Footprint(report.Side));
                    totals.Add((report.Side, point.Phase, point.Totals));
                }
            }
        }

        var latencies = new List<LatencyRunResult>();

        for (var run = 1; run <= settings.LatencyRuns; run++)
        {
            var file = $"latency-{run}.json";

            await RunNodeAsync(settings, image, folder, NodeProgram.LatencyArguments(settings, file), settings.WarmUp + settings.Duration, cancellationToken);

            latencies.Add(new LatencyRunResult(NodeJson.Read<LatencyReport>(Path.Combine(folder, file)).Classes,
                new IssuingOverhead(0, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero)));
        }

        var scalingTime = (settings.ScalingWarmUp + settings.ScalingDuration) * settings.ScalingThreads.Count * settings.ScalingRounds;

        await RunNodeAsync(settings, image, folder, NodeProgram.ScalingArguments(settings, "scaling.json"), scalingTime, cancellationToken);

        var scaling = NodeJson.Read<ScalingReport>(Path.Combine(folder, "scaling.json")).Points;
        var results = new GateResults(manifest.Name, manifest.Text, image, machine is null ? [] : [machine], [], footprints, latencies, scaling);

        return Finish(folder,
        [
            .. Report(results, kind, releaseFigures),
            "",
            .. GateReport.RenderTotals(totals, releaseFigures && kind == NodeRunKindEnum.Gate),
        ]);
    }

    // The settings of a smoke run: the manifest's limits, settings of the garbage collector and rates, one
    // memory run, one short latency run, and one short round of the scaling at two numbers of readers.
    private static NodeSettings Smoke(NodeSettings settings) => settings with
    {
        WarmUp = TimeSpan.FromSeconds(5),
        Duration = TimeSpan.FromSeconds(10),
        LatencyRuns = 1,
        MemoryRuns = 1,
        ScalingThreads = [1, 2],
        ScalingWarmUp = TimeSpan.FromSeconds(1),
        ScalingDuration = TimeSpan.FromSeconds(3),
        ScalingRounds = 1,
    };

    // Publishes the program for linux-x64 and builds the node's image on the local base image, tagged with
    // the commit of the working tree, marked dirty when the tree has changes that are not committed.
    // Returns the tag. The base image is never pulled: without it the run fails.
    private static async Task<string> BuildImageAsync(CancellationToken cancellationToken)
    {
        var commit = (await HostCommands.RunAsync("git", ["rev-parse", "HEAD"], cancellationToken)).Trim();
        var dirty = (await HostCommands.RunAsync("git", ["status", "--porcelain"], cancellationToken)).Length > 0;
        var image = $"{ImageName}:{commit}{(dirty ? "-dirty" : "")}";
        var publish = Path.GetFullPath(Path.Combine(".local", "node", "publish"));

        if (Directory.Exists(publish))
        {
            Directory.Delete(publish, recursive: true);
        }

        await HostCommands.RunAsync("docker", ["image", "inspect", "--format", "{{.Id}}", BaseImage], cancellationToken);
        await HostCommands.RunAsync("dotnet",
            ["publish", "Moltaro.Lattice.Measurements", "-c", "Release", "-r", "linux-x64", "--self-contained", "false", "-p:UseAppHost=false", "-o", publish],
            cancellationToken);
        await HostCommands.RunAsync("docker",
            ["build", "--pull=false", "--file", Path.Combine("Moltaro.Lattice.Measurements", "Dockerfile"), "--tag", image, publish],
            cancellationToken);

        return image;
    }

    // Runs one node to its end. A node that does not end within the time its run is set to take and the
    // allowance for loading is ended, with every container of the runs, and the run fails.
    private static async Task RunNodeAsync(NodeSettings settings, string image, string folder, IReadOnlyList<string> programArguments,
        TimeSpan runTime, CancellationToken cancellationToken)
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        bound.CancelAfter(runTime + LoadAllowance);

        try
        {
            await HostCommands.RunAsync("docker", RunArguments(settings, image, folder, programArguments), bound.Token);
        }
        catch (OperationCanceledException)
        {
            var running = await HostCommands.RunAsync("docker", ["ps", "--quiet", "--filter", $"label={RunLabel}"], CancellationToken.None);

            foreach (var container in running.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                await HostCommands.RunAsync("docker", ["rm", "--force", container], CancellationToken.None);
            }

            throw;
        }
    }

    // Writes the report into the folder of the invocation and returns it.
    private static IReadOnlyList<string> Finish(string folder, IReadOnlyList<string> report)
    {
        File.WriteAllLines(Path.Combine(folder, "report.txt"), report);

        return report;
    }
}
