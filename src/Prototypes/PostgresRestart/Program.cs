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
if (args is not [var phase, var store, var port, var rows, var size] ||
    phase is not ("seed" or "master" or "child1" or "child2" or "verify") ||
    !int.TryParse(rows, out var count) || count < 3 || !int.TryParse(size, out var batchSize) || batchSize < 1)
{
    throw new ArgumentException("Expected seed|master|child1|child2|verify <store> <port> <count >= 3> <batchSize >= 1>");
}

var address = new Uri($"lattice://127.0.0.1:{port}");
var openTimeout = TimeSpan.FromMinutes(5);
var options = phase is "child1" or "child2"
    ? new LatticeDatabaseOptions
    {
        Role = LatticeRoleEnum.Child,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        MasterUri = address,
        OpenTimeout = openTimeout,
    }
    : new LatticeDatabaseOptions
    {
        PersistenceProvider = new LatticePostgreSqlProvider(
            Environment.GetEnvironmentVariable("LATTICE_SAMPLE_POSTGRES") ??
                throw new InvalidOperationException("Set LATTICE_SAMPLE_POSTGRES to a disposable database."),
            store),
        Schema = phase == "seed" ? LatticeSchema.Compile(Product.Schema) : null,
        ListenUri = phase == "master" ? address : null,
        OpenTimeout = openTimeout,
    };

var timer = Stopwatch.StartNew();
await using var database = await LatticeDatabase.OpenAsync(options);
timer.Stop();
if (database.State != LatticeDatabaseStateEnum.Ready)
{
    throw new InvalidOperationException($"Open returned in state {database.State}.");
}

Console.WriteLine($"{phase} ready_ms={timer.Elapsed.TotalMilliseconds:F2} position={database.Position}");
var products = database.Set<Product>();
if (phase == "seed")
{
    timer.Restart();
    for (long first = 1; first <= count; first += batchSize)
    {
        if (batchSize == 1)
        {
            await products.InsertAsync(Product.Create(first));
            continue;
        }

        using var batch = database.CreateWriteBatch();
        for (long id = first; id <= count && id < first + batchSize; id++)
        {
            batch.Insert(Product.Create(id));
        }

        await batch.CommitAsync();
    }

    Console.WriteLine($"seed inserts={count} batch_size={batchSize} insert_ms={timer.Elapsed.TotalMilliseconds:F2}");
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
    await WaitAsync("live.position");
    var target = ReadPosition("live.position");
    await database.WaitForPositionAsync(target);
    if (target == initial || database.Position != target)
    {
        throw new InvalidOperationException($"{phase} did not advance from {initial} to {target}.");
    }

    Verify(live: true);
    Publish($"{phase}.done", target);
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
