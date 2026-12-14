using System.Text.Json;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.TestNode;

// One database per process. Report readiness on stdout and hold the master until
// the parent closes stdin or kills this process. Keep connection strings off argv.
internal static class Program
{
    private static async Task Main(string[] args)
    {
        if (args is ["memory"])
        {
            await using var memory = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
            {
                Schema = DurableSchema.Compile(),
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly
            });
            var loaded = AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetName().Name);
            Console.WriteLine(JsonSerializer.Serialize(loaded));
            return;
        }

        await RunMasterAsync(args[0], args[1]);
    }

    private static async Task RunMasterAsync(string command, string store)
    {
        var provider = new ReportingProvider(
            Environment.GetEnvironmentVariable("LATTICE_TEST_POSTGRES")!, store, command == "interrupt");
        await using var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            Schema = command switch
            {
                "create" or "interrupt" => DurableSchema.Compile(),
                "reopen" => null,
                _ => throw new ArgumentException("Expected create, interrupt or reopen.")
            },
            PersistenceProvider = provider
        });
        var report = new MasterReport(master.Position.ToString(), DurableSchema.Saved(master.Schema), provider.Catalog);
        Console.WriteLine(JsonSerializer.Serialize(report));
        Console.ReadLine();
    }
}
