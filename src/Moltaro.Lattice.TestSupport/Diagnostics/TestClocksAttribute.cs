using System.Reflection;
using Moltaro.Lattice.TestSupport.Concurrency;
using Xunit;
using Xunit.Sdk;
using Xunit.v3;

namespace Moltaro.Lattice.TestSupport.Diagnostics;

// Adds to the output of a test that failed how each clock it made stood, so that a wait that ended because the test moved no
// clock is not looked for in the engine. The clocks are kept beside the test and only until it ends, and held weakly, since
// a test may look for what an instance or a clock still holds. Every test project has it (Directory.Build.targets).
[AttributeUsage(AttributeTargets.Assembly)]
internal sealed class TestClocksAttribute : BeforeAfterTestAttribute
{
    // Nothing is noted outside a test, as for a clock that a fixture of several tests makes.
    public static void Note(ControlledTime clock)
    {
        if (TestContext.Current.Test is { } test)
        {
            var clocks = (List<WeakReference<ControlledTime>>)TestContext.Current.KeyValueStorage.GetOrAdd(KeyOf(test), _ => new List<WeakReference<ControlledTime>>())!;

            lock (clocks)
            {
                clocks.Add(new WeakReference<ControlledTime>(clock));
            }
        }
    }

    public override void After(MethodInfo methodUnderTest, IXunitTest test)
    {
        if (!TestContext.Current.KeyValueStorage.TryRemove(KeyOf(test), out var noted) || TestContext.Current.TestState?.Result != TestResult.Failed)
        {
            return;
        }

        var output = TestContext.Current.TestOutputHelper!;

        foreach (var reference in (List<WeakReference<ControlledTime>>)noted!)
        {
            if (reference.TryGetTarget(out var clock))
            {
                output.WriteLine($"A clock of the test: {clock.Describe()}.");
            }
        }

        output.WriteLine("The test moves its time itself, so a part of an instance for which it names no clock stands still (EngineTestInputs.Time).");
    }

    private static string KeyOf(ITest test) => $"{nameof(TestClocksAttribute)} {test.UniqueID}";
}
