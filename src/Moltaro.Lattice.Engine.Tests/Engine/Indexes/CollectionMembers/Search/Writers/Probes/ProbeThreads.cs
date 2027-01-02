namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search.Writers.Probes;

// Threads of a probe, each of which makes its step again and again until the probe is over or one of them fails. One that
// does not end within the bound fails the probe, which says what every thread that still ran was at.
internal static class ProbeThreads
{
    public static async Task RunAsync(ITestOutputHelper output, Func<bool> isOver, params (Action Step, Func<string> At)[] threads)
    {
        var failed = false;
        var running = threads.Select(thread => OwnThread.Run(() => Repeat(thread.Step))).ToArray();

        while (!isOver() && !Volatile.Read(ref failed))
        {
            await Task.Delay(20);
        }

        Volatile.Write(ref failed, true);
        var ended = Task.WhenAll(running);

        if (await Task.WhenAny(ended, Task.Delay(TestWait.Bound)) != ended)
        {
            var still = $"These threads did not end: {string.Join("; ", threads.Where((_, place) => !running[place].IsCompleted).Select(thread => thread.At()))}.";
            output.WriteLine(still);
            Assert.Fail(still);
        }

        await ended;

        void Repeat(Action step)
        {
            try
            {
                while (!Volatile.Read(ref failed))
                {
                    step();
                }
            }
            catch
            {
                Volatile.Write(ref failed, true);

                throw;
            }
        }
    }
}
