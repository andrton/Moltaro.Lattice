using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting;

// Tells a test that a write the arena refused has begun to wait, through the switch of the engine that runs
// once when it does (EngineDatabase.ArmWaitSwitch), so that a test knows the write waits instead of giving
// it a window of time. A refused write waits in its resolution (docs/decisions/write-admission.md, "Master
// writes under memory pressure"): for the writes admitted before it, for the writes in flight while it
// holds back later ones, or for the reads that hold retired memory; the switch runs at the first of these
// waits that the write has to make.
internal static class RefusedWriteWait
{
    // Completes when the next write the arena refused begins to wait. The switch runs on the thread of
    // the write and only completes the task, whose continuations run elsewhere.
    public static Task Begins(EngineDatabase database)
    {
        var begins = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        database.ArmWaitSwitch(() => begins.TrySetResult());

        return begins.Task;
    }

    // The write began to wait before it ended: a write that the arena refused instead of waiting, or
    // that succeeded without the memory the held read or the earlier write keeps, ends without
    // beginning to wait.
    public static async Task ExpectWaitingAsync(Task waits, Task write)
    {
        await Task.WhenAny(waits, write).WaitAsync(Bound);

        Assert.True(waits.IsCompleted, $"The write ended without waiting for what holds the memory it needs: {Outcome(write)}.");
        Assert.False(write.IsCompleted, $"The write ended while what holds the memory it needs was in progress: {Outcome(write)}.");
    }

    // How a task ended, for the message of a failed assertion.
    public static string Outcome(Task task) =>
        task.IsCompleted ? task.Exception?.InnerException?.ToString() ?? "it completed" : "it had not ended";
}
