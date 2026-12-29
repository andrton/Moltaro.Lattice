using System.Globalization;
using System.Text.RegularExpressions;
using Moltaro.Lattice.TestSupport.Diagnostics;

namespace Moltaro.Lattice.Engine.Tests.Engine;

public sealed partial class PoolWatchTests
{
    // In a process of its own, whose pool the test may take whole.
    [Fact]
    public async Task State_of_the_system_says_for_how_long_the_pool_stood_still_after_it_goes_on() =>
        await TestApplication.RunAloneAsync(
            $"{typeof(PoolWatchTests).FullName}.{nameof(State_of_the_system_says_for_how_long_the_pool_stood_still_after_it_goes_on_where_nothing_else_runs)}", cases: 1);

    [Fact(Explicit = true)]
    public async Task State_of_the_system_says_for_how_long_the_pool_stood_still_after_it_goes_on_where_nothing_else_runs()
    {
        // The least that the pool takes as its largest size.
        var threads = Environment.ProcessorCount;
        ThreadPool.GetMaxThreads(out _, out var ports);
        Assert.True(ThreadPool.SetMinThreads(threads, 1) && ThreadPool.SetMaxThreads(threads, ports));

        await OwnThread.Run(() =>
        {
            using var over = new ManualResetEventSlim();
            var holding = Enumerable.Range(0, threads).Select(_ => Task.Run(() => over.Wait(TestWait.Bound))).ToArray();

            var noticed = SpinWait.SpinUntil(() => LongestWait() >= 1, TestWait.Bound / 2);
            over.Set();
            Task.WaitAll(holding);
            Assert.True(noticed, $"Every thread of the pool was held. {SystemState.Describe()}");
        });

        Assert.True(LongestWait() >= 1, SystemState.Describe());
    }

    // In seconds; 0 when nothing says it.
    private static double LongestWait() =>
        Waited().Match(SystemState.Describe()) is { Success: true } match ? double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : 0;

    [GeneratedRegex(@" waited at most (\d+\.\d) s, until ")]
    private static partial Regex Waited();
}
