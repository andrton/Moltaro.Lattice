using System.Text.Json;
using Moltaro.Lattice.PostgreSql;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Options;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.TestNode;

// A master that meets a call to its store that never returns, or a network that the parent has silenced. It closes, and then
// nothing but what it left behind can keep the process.
internal static class HangingMaster
{
    // The command of the node, and behind it the call that hangs, or the path.
    public const string Command = "hang-";
    public const string Open = "open";
    public const string Commit = "commit";
    public const string Save = "save";
    public const string Close = "close";
    public const string Path = "path";

    private static readonly TimeSpan Attempt = TimeSpan.FromSeconds(2);

    public static async Task RunAsync(string connectionString, string store, string call)
    {
        var provider = new HangingProvider(new LatticePostgreSqlProvider(connectionString, store), call);
        var defaults = new LatticeDatabaseOptions();
        var master = LatticeDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = DurableSchema.Compile(),
            PersistenceProvider = provider,
            OpenTimeout = TimeSpan.FromSeconds(10),
            PersistenceAttemptTimeout = Attempt,
            PersistenceRecoveryTimeout = Attempt,
            CheckpointJournalBytes = call == Save ? 1 : defaults.CheckpointJournalBytes,
        });
        try
        {
            await master.OpenAsync();
            Console.WriteLine(JsonSerializer.Serialize(master.State.ToString()));
            if (call == Path)
            {
                // The parent silences the path first.
                Console.ReadLine();
            }

            var items = master.Set("Item");
            await items.InsertAsync(DurableSchema.Item(items, 1, 1, 1));
            if (call == Save)
            {
                await provider.Hangs.WaitAsync(TestWait.Bound);
            }

            await master.CloseAsync();
        }
        catch (LatticeException)
        {
            // The open, the write or the close failed for the call. The process ends all the same.
            await master.CloseAsync().AsTask().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        if (call != Path && !provider.Hangs.IsCompleted)
        {
            throw new InvalidOperationException($"The call was never made: {call}.");
        }
    }
}
