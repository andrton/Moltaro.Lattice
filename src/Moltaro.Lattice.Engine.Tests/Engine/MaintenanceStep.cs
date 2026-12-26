using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine;

// The engine refuses a step or a turn of its maintenance while another thread holds the lock of the writes, and others hold
// it at moments that a test does not see: a child that has published its position and not yet left the lock, a master that
// takes the acknowledgement of its child. A refused step has done nothing, so only the admission is tried again, and the
// first admitted one supplies the result of the test.
internal static class MaintenanceStep
{
    public static void RunTurn(EngineDatabase node) =>
        Assert.True(SpinWait.SpinUntil(node.TryRunMaintenanceTurn, Bound), "The engine did not admit a turn of the maintenance.");

    public static void Run(EngineDatabase node, Action<DatabaseParts> step) =>
        Assert.True(SpinWait.SpinUntil(() => node.TryRunMaintenanceStep(step), Bound), "The engine did not admit the step.");

    public static async Task<T> RunAfterAdmissionAsync<T>(EngineDatabase node, Func<DatabaseParts, T> operation)
    {
        using var stop = new CancellationTokenSource(Bound);
        T observed = default!;
        Action<DatabaseParts> run = parts => observed = operation(parts);
        while (!node.TryRunMaintenanceStep(run))
        {
            stop.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }

        return observed;
    }
}
