using Moltaro.Lattice.TestSupport.Diagnostics;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication;

// A master and its children with nothing under way between them: for a test that reads what a node holds at rest. A child
// that has applied a change still tells its master, and a write that has returned still leaves its charges behind on
// other threads.
internal static class Settled
{
    // Waits until two readings in a row find nothing under way at any node, with no frame between them. Every child of the
    // master is given: a connection of another one, as of a child that has closed, is still under way. Every node is open
    // and every child connected: a child that has lost its master is at rest once it pauses (PausesAsync). The clocks are
    // the test's: what only a clock would end has to end first.
    public static async Task WaitAsync(EngineDatabase master, params EngineDatabase[] children)
    {
        ulong[]? before = null;
        string[] underWay = [];

        await Eventually.HoldsAsync(() =>
        {
            var marks = new List<ulong>();
            underWay = [.. Read(master, "the master", children.Length, marks)
                .Concat(children.SelectMany((child, index) => Read(child, $"child {index + 1}", connections: 0, marks)))];

            var passed = before is not null && marks.SequenceEqual(before);
            before = underWay.Length == 0 ? [.. marks] : null;
            return passed && underWay.Length == 0;
        }, () => $"The nodes did not settle: {(underWay.Length == 0 ? "frames pass all the time" : string.Join("; ", underWay))}. {SystemState.Describe()}");
    }

    private static List<string> Read(EngineDatabase node, string name, int connections, List<ulong> marks)
    {
        EngineActivity activity;
        try
        {
            activity = node.UnderWay();
        }
        catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.Unavailable)
        {
            // A child that loads its database again.
            return [$"{name}: {exception.Message}"];
        }

        marks.AddRange(activity.Marks);
        List<string> underWay = [.. activity.UnderWay.Select(what => $"{name}: {what}")];
        if (activity.Connections != connections)
        {
            underWay.Add($"{name}: {activity.Connections} connections of children, {connections} expected");
        }

        return underWay;
    }
}
