using Moltaro.Lattice;
using Npgsql;

namespace ApplicationTables;

// The tables, one master and two nodes, in one process and over real connections between them.
internal sealed class Cluster : IAsyncDisposable
{
    private readonly NpgsqlDataSource _source;
    private readonly NpgsqlDataSource _control;
    private readonly MarkBoard _board;
    private readonly Uri _address;
    private TableMaster _master;

    private Cluster(NpgsqlDataSource source, NpgsqlDataSource control, StockTables tables, MarkBoard board, TableMaster master, StockNode[] nodes, StockCounters counters)
    {
        _source = source;
        _control = control;
        Tables = tables;
        _board = board;
        _master = master;
        _address = master.Database.ListenUri!;
        Nodes = nodes;
        Counters = counters;
    }

    public StockTables Tables { get; }
    public StockNode[] Nodes { get; }
    public StockCounters Counters { get; }

    public static async Task<Cluster> OpenAsync(string connectionString, int products, bool checkVersion, bool compareWithTable)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = "stock", MaxPoolSize = 50, Enlist = false };
        var source = NpgsqlDataSource.Create(settings.ConnectionString);

        // The audit and the faults have connections of their own, which are never ended.
        settings.ApplicationName = "stock-control";
        var control = NpgsqlDataSource.Create(settings.ConnectionString);
        var tables = new StockTables(source, control, checkVersion);
        await tables.CreateAsync(products);
        var board = new MarkBoard();
        var counters = new StockCounters();

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var master = await TableMaster.OpenAsync(tables, board, new Uri("lattice://127.0.0.1:0"));
        var loaded = System.Diagnostics.Stopwatch.GetElapsedTime(started);
        started = System.Diagnostics.Stopwatch.GetTimestamp();
        var nodes = new StockNode[2];
        for (var index = 0; index < nodes.Length; index++)
        {
            nodes[index] = await StockNode.OpenAsync(master.Database.ListenUri!, tables, board, counters, compareWithTable);
        }

        Console.WriteLine($"{products * 2:N0} balances: the master loaded them in {loaded.TotalMilliseconds:N0} ms, " +
            $"two nodes one after the other in {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:N0} ms");
        nodes[0].Other = nodes[1];
        nodes[1].Other = nodes[0];
        return new Cluster(source, control, tables, board, master, nodes, counters);
    }

    // The master stops and another one starts from the tables, at the same address. The nodes come back by themselves.
    public async Task RestartMasterAsync()
    {
        await _master.DisposeAsync();
        _master = await TableMaster.OpenAsync(Tables, _board, _address);
    }

    // Compares the tables with their own ledger, and the memory of every node with the tables. True when all agree.
    public async Task<bool> AuditAsync()
    {
        var patience = DateTime.UtcNow.AddSeconds(15);
        var audit = await Tables.AuditAsync();
        while (audit.Marks > 0 && DateTime.UtcNow < patience)
        {
            await Task.Delay(50);
            audit = await Tables.AuditAsync();
        }

        var rows = await Tables.ReadAllAsync();
        var behind = new List<int>();
        foreach (var database in Nodes.Select(node => node.Database).Append(_master.Database))
        {
            await CaughtUpAsync(database, patience);
            var set = database.Set<StockBalance>();
            behind.Add(rows.Count(row => set.Get(row.Id) is not { } copy || copy.Quantity != row.Quantity || copy.RowVersion != row.RowVersion));
        }

        Console.WriteLine($"  balances that differ from their ledger: {audit.Wrong}, negative: {audit.Negative}, marks left: {audit.Marks}");
        Console.WriteLine($"  rows that differ from the table: node 1 {behind[0]}, node 2 {behind[1]}, master {behind[2]}");

        // A run that saved nothing has shown nothing.
        return Counters.Commits > 0 && audit == (0, 0, 0) && behind.All(count => count == 0);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var node in Nodes)
        {
            await node.Database.DisposeAsync();
        }

        await _master.DisposeAsync();
        await _source.DisposeAsync();
        await _control.DisposeAsync();
    }

    // After a restart of the master a node holds the old copy until it has loaded the new one.
    private async Task CaughtUpAsync(ILatticeDatabase database, DateTime patience)
    {
        while (true)
        {
            try
            {
                await database.WaitForPositionAsync(_master.Database.Position);
                return;
            }
            catch (LatticeException) when (DateTime.UtcNow < patience)
            {
                await Task.Delay(50);
            }
        }
    }
}
