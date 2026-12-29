using System.ComponentModel;
using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Moltaro.Lattice.Tests.Views;

// A consumer in an empty directory, outside the repository's props and targets.
// The local feed is filled from the assemblies built for this test run.
internal sealed class SdkViewProject : IDisposable
{
    public const string Version = "0.0.0-s22-sdk-test";

    // The bound of one command, counted from after its start until it exits; neither its start nor its stop
    // at the bound is in it. It guards against a command that hangs and against nothing else: a command that
    // reaches it fails the test with a timeout. The commands take a few seconds on an idle machine; with a
    // full test run, two clean builds and spinning threads beside them one took 104 s, and under heavier
    // load a pack took more than 120 s. Five minutes is above both, and a larger bound costs nothing while
    // the commands end.
    private static readonly TimeSpan CommandBound = TimeSpan.FromMinutes(5);

    // The bound of the end of the output of a command that exited, and of the stop of a command that reached
    // CommandBound: the end of its killed tree and of its output. A process outside that tree may still hold
    // the pipes of the output open, and the wait must not turn into a hang; what was read by then is reported.
    private static readonly TimeSpan StopBound = TimeSpan.FromSeconds(30);

    private readonly string _root = Directory.CreateTempSubdirectory("lattice-view-").FullName;

    private bool _stopped;

    public SdkViewProject()
    {
        var target = new DirectoryInfo(AppContext.BaseDirectory);
        Configuration = target.Parent!.Name;
        Target = target.Name;
        Source = FindSource(target);
        Feed = Directory.CreateDirectory(Path.Combine(_root, "feed")).FullName;

        File.Copy(Path.Combine(Source, "global.json"), Path.Combine(_root, "global.json"));
    }

    public string Source { get; }

    public string Configuration { get; }

    public string Target { get; }

    public string Feed { get; }

    public void Write(string project, string file, string text)
    {
        var location = Directory.CreateDirectory(Path.Combine(_root, project)).FullName;
        File.WriteAllText(Path.Combine(location, file), text);
    }

    public string FileOf(string project, string path) => Path.Combine(_root, project, path);

    public async Task PackBuiltAsync(string name)
    {
        var project = Path.Combine(Source, name, name + ".csproj");
        var result = await DotNetAsync("", "pack", project, "--no-build", "--configuration", Configuration,
            $"-p:PackageVersion={Version}", "--output", Feed, "--nologo");
        Assert.True(result.ExitCode == 0, result.Output);
    }

    public async Task PackModelsAsync(string project)
    {
        var result = await DotNetAsync(project, "pack", "--configuration", Configuration, $"-p:PackageVersion={Version}",
            "--output", Feed, "--nologo");
        Assert.True(result.ExitCode == 0, result.Output);
    }

    public Task<(int ExitCode, string Output)> BuildAsync(string project) =>
        DotNetAsync(project, "build", "--configuration", Configuration, "--nologo", $"-p:RestoreSources={Feed}");

    public Task<(int ExitCode, string Output)> RunAsync(string project) =>
        DotNetAsync(project, "run", "--no-build", "--configuration", Configuration);

    public string[] References(string name)
    {
        using var stream = File.OpenRead(Path.Combine(Source, name, "bin", Configuration, Target, name + ".dll"));
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();

        return [.. metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name))];
    }

    // A command stopped at its bound, or whose output did not end, leaves the consumer behind: its killed tree
    // or the process that holds its output may still hold the files, and the files show how far it came.
    public void Dispose()
    {
        if (!_stopped)
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // The output of a command begins with the command, its exit code and its duration, so that a failed
    // assertion on it names how the command ended even when the command wrote nothing.
    private async Task<(int ExitCode, string Output)> DotNetAsync(string project, params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.Combine(_root, project),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["NUGET_PACKAGES"] = Path.Combine(_root, "packages");
        start.Environment["LATTICE_BUILD_MARKER"] = Path.Combine(_root, "model-executed");

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        var command = $"'dotnet {string.Join(' ', arguments)}' in {start.WorkingDirectory}";
        var clock = Stopwatch.StartNew();
        Process process;
        try
        {
            process = Process.Start(start)!;
        }
        catch (Win32Exception error)
        {
            throw new InvalidOperationException($"{command} did not start: {error.Message}", error);
        }

        using (process)
        {
            var standard = new StringBuilder();
            var errors = new StringBuilder();
            var reading = Task.WhenAll(
                OwnThread.Run(() => ReadInto(process.StandardOutput, standard)),
                OwnThread.Run(() => ReadInto(process.StandardError, errors)));
            using var bound = new CancellationTokenSource(CommandBound);
            try
            {
                await process.WaitForExitAsync(bound.Token);
            }
            catch (OperationCanceledException)
            {
                _stopped = true;
                process.Kill(entireProcessTree: true);

                var stop = Task.WhenAll(process.WaitForExitAsync(), reading);
                var stopped = await Task.WhenAny(stop, Task.Delay(StopBound)) == stop;
                var stopping = stopped ? "was stopped" : $"was stopped, but its end and its output did not come within {StopBound.TotalSeconds} s";

                throw new TimeoutException($"{command} did not exit within {CommandBound.TotalSeconds} s and {stopping}; " +
                    $"the consumer is kept in {_root}.{Environment.NewLine}{Report(standard, errors)}");
            }

            try
            {
                await reading.WaitAsync(StopBound);
            }
            catch (TimeoutException)
            {
                _stopped = true;

                throw new TimeoutException($"{command} exited with {process.ExitCode} after {clock.ElapsedMilliseconds} ms, " +
                    $"but its output did not end within {StopBound.TotalSeconds} s; the consumer is kept in {_root}." +
                    $"{Environment.NewLine}{Report(standard, errors)}");
            }

            var report = Report(standard, errors);
            return (process.ExitCode, $"{command} exited with {process.ExitCode} (0x{process.ExitCode:X8}) after {clock.ElapsedMilliseconds} ms.{Environment.NewLine}{report}");
        }
    }

    // Copies a stream of the command into the text as it comes, so that what was read is there to report also
    // when the stream does not end. The text is locked: the copy appends while a report may read it.
    private static void ReadInto(StreamReader reader, StringBuilder text)
    {
        var buffer = new char[4096];
        int count;

        while ((count = reader.Read(buffer)) > 0)
        {
            lock (text)
            {
                text.Append(buffer, 0, count);
            }
        }
    }

    private static string Report(StringBuilder output, StringBuilder errors) =>
        $"Standard output:{Environment.NewLine}{TextOf(output)}{Environment.NewLine}Standard error:{Environment.NewLine}{TextOf(errors)}";

    private static string TextOf(StringBuilder text)
    {
        lock (text)
        {
            return text.ToString();
        }
    }

    private static string FindSource(DirectoryInfo directory)
    {
        for (var at = directory; at is not null; at = at.Parent)
        {
            if (File.Exists(Path.Combine(at.FullName, "Moltaro.Lattice.slnx")))
            {
                return at.FullName;
            }
        }

        throw new InvalidOperationException("Cannot find Moltaro.Lattice.slnx above the tests.");
    }
}
