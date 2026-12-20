using System.Diagnostics;
using System.Globalization;
using Moltaro.Lattice;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.PostgreSql;
using Moltaro.Lattice.Schema;
using PostgresRestart;

// Use a fresh shared working directory and PostgreSQL schema per run. After seed exits,
// restart PostgreSQL, launch master, then both children when master.ready appears.
// Run verify once all three processes have exited successfully.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
int concurrency = 1;
if (args is not [var phase, var store, var port, var rows, var size, ..] || args.Length > 6 ||
    phase is not ("seed" or "master" or "child1" or "child2" or "verify") ||
    !int.TryParse(rows, out var count) || count < 3 || !int.TryParse(size, out var batchSize) || batchSize < 1 ||
    (args.Length == 6 && (batchSize != 1 || !int.TryParse(args[5], out concurrency) || concurrency < 1 || concurrency > count)))
{
    throw new ArgumentException("Expected seed|master|child1|child2|verify <store> <port> <count >= 3> <batchSize >= 1> " +
        "[concurrency from 1 to count for batchSize 1]");
}

var address = new Uri($"lattice://127.0.0.1:{port}");
var openTimeout = TimeSpan.FromMinutes(5);
const string databaseName = "products";
var options = phase is "child1" or "child2"
    ? new LatticeDatabaseOptions
    {
        DatabaseName = databaseName,
        Role = LatticeRoleEnum.Child,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        MasterUri = address,
        OpenTimeout = openTimeout,
    }
    : new LatticeDatabaseOptions
    {
        DatabaseName = databaseName,
        PersistenceProvider = new LatticePostgreSqlProvider(
            Environment.GetEnvironmentVariable("LATTICE_SAMPLE_POSTGRES") ??
                throw new InvalidOperationException("Set LATTICE_SAMPLE_POSTGRES to a disposable database."),
            store),
        Schema = phase == "seed" ? LatticeSchema.Compile(Product.Schema) : null,
        ListenUri = phase == "master" ? address : null,
        OpenTimeout = openTimeout,
    };

var timer = new Stopwatch();
long beforeOpen = GC.GetTotalAllocatedBytes(precise: true);
timer.Start();
await using var database = await LatticeDatabase.OpenAsync(options);
timer.Stop();
long openBytes = GC.GetTotalAllocatedBytes(precise: true) - beforeOpen;
if (database.State != LatticeDatabaseStateEnum.Ready)
{
    throw new InvalidOperationException($"Open returned in state {database.State}.");
}

Console.WriteLine($"{phase} ready_ms={timer.Elapsed.TotalMilliseconds:F2} position={database.Position} ready_allocated_bytes={openBytes}");
var products = database.Set<Product>();
if (phase == "seed")
{
    timer.Restart();
    if (batchSize == 1)
    {
        await Task.WhenAll(Enumerable.Range(1, concurrency).Select(InsertSinglesAsync));
    }
    else
    {
        for (long first = 1; first <= count; first += batchSize)
        {
            using var batch = database.CreateWriteBatch();
            for (long id = first; id <= count && id < first + batchSize; id++)
            {
                batch.Insert(Product.Create(id));
            }

            await batch.CommitAsync();
        }
    }

    timer.Stop();
    Console.WriteLine($"seed inserts={count} batch_size={batchSize} insert_ms={timer.Elapsed.TotalMilliseconds:F2} " +
        $"concurrency={concurrency} insert_seconds={timer.Elapsed.TotalSeconds:F6} " +
        $"confirmed_inserts_per_second={count / timer.Elapsed.TotalSeconds:F2}");
    await products.ReplaceAsync(Product.Create(1, revised: true));
    var deletion = await products.DeleteAsync((long)count);
    if (!deletion.Changed)
    {
        throw new InvalidOperationException($"Product {count} was absent before delete.");
    }

    Publish("seed.position", deletion.Position);
}

var initial = ReadPosition(phase == "verify" ? "live.position" : "seed.position");
if (database.Position != initial)
{
    throw new InvalidOperationException($"{phase} expected {initial}, found {database.Position}.");
}

if (phase == "master")
{
    Publish("master.ready", initial);
}

Verify(live: phase == "verify");
if (phase == "master")
{
    // Neither child can see the live write during its initial verification.
    await WaitAsync("child1.ready");
    await WaitAsync("child2.ready");
    timer.Restart();
    var write = await products.ReplaceAsync(Product.Create(2, revised: true));
    Console.WriteLine($"master live_write_ms={timer.Elapsed.TotalMilliseconds:F2} position={write.Position}");
    Publish("live.position", write.Position);
    Verify(live: true);
    await WaitAsync("child1.done");
    await WaitAsync("child2.done");
}
else if (phase is "child1" or "child2")
{
    Publish($"{phase}.ready", initial);
    timer.Restart();
    await WaitAsync("live.position");
    var target = ReadPosition("live.position");
    double markerWait = timer.Elapsed.TotalMilliseconds;
    timer.Restart();
    await database.WaitForPositionAsync(target);
    timer.Stop();
    Console.WriteLine($"{phase} marker_wait_ms={markerWait:F2} position_wait_ms={timer.Elapsed.TotalMilliseconds:F3}");
    if (target == initial || database.Position != target)
    {
        throw new InvalidOperationException($"{phase} did not advance from {initial} to {target}.");
    }

    Verify(live: true);
    Publish($"{phase}.done", target);
}

async Task InsertSinglesAsync(int first)
{
    // Each producer owns a disjoint stride and waits for confirmation before submitting again.
    for (long id = first; id <= count; id += concurrency)
    {
        await products.InsertAsync(Product.Create(id));
    }
}

void Verify(bool live)
{
    timer.Restart();
    var bySku = products.Index("BySku");
    for (long id = 1; id <= count; id++)
    {
        bool revised = id == 1 || (live && id == 2);
        var expected = id == count ? null : Product.Create(id, revised);
        if (products.Get(id) != expected)
        {
            throw new InvalidOperationException($"{phase} wrong product at key {id}.");
        }

        if (expected != null && bySku.Find(IndexKey.Equal(expected.Sku)).SingleOrDefault() != expected)
        {
            throw new InvalidOperationException($"{phase} wrong index result for {expected.Sku}.");
        }

        if ((revised || id == count) && bySku.Find(IndexKey.Equal(Product.Create(id).Sku)).Any())
        {
            throw new InvalidOperationException($"{phase} stale index entry for product {id}.");
        }
    }

    if (products.Enumerate().LongCount() != count - 1)
    {
        throw new InvalidOperationException($"{phase} expected {count - 1} products.");
    }

    Console.WriteLine($"{phase} verified={count - 1} deleted=1 live={live} position={database.Position} verify_ms={timer.Elapsed.TotalMilliseconds:F2}");
}

static LatticePosition ReadPosition(string path) => LatticePosition.Parse(File.ReadAllText(path));

static void Publish(string path, LatticePosition position)
{
    // Rename only a completed file so readers cannot observe partial position text.
    File.WriteAllText(path + ".tmp", position.ToString());
    File.Move(path + ".tmp", path);
}

static async Task WaitAsync(string path)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
    while (!File.Exists(path))
    {
        await Task.Delay(20, deadline.Token);
    }
}
