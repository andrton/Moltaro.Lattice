using System.Collections.Concurrent;
using System.Diagnostics;
using ApplicationTables;

var connectionString = Environment.GetEnvironmentVariable("LATTICE_TEST_POSTGRES")
    ?? throw new InvalidOperationException("Set LATTICE_TEST_POSTGRES to a disposable database.");

var mode = args.ElementAtOrDefault(0) ?? "check";
var seconds = int.Parse(args.ElementAtOrDefault(1) ?? "10");
var flags = args.Skip(2).ToHashSet();

return mode switch
{
    "check" => await CheckAsync(),
    "measure" => await MeasureAsync(),
    _ => throw new ArgumentException($"Unknown mode {mode}."),
};

// Callers on two nodes, fifteen unless told otherwise, move, receive and issue few products, so that they meet all the time.
async Task<int> CheckAsync()
{
    var faults = flags.Contains("faults");
    await using var cluster = await Cluster.OpenAsync(connectionString, 8, checkVersion: !flags.Contains("no-version"), compareWithTable: !faults);
    using var end = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
    var outcomes = new ConcurrentDictionary<OutcomeEnum, int>();
    var count = int.Parse(flags.SingleOrDefault(flag => flag.StartsWith("callers="))?[8..] ?? "15");
    var callers = Enumerable.Range(0, count).Select(caller => Task.Run(async () =>
    {
        var random = new Random(caller);
        while (!end.IsCancellationRequested)
        {
            var product = $"p{random.Next(1, 9)}";
            var (from, to) = random.Next(6) switch
            {
                0 => ((string?)null, (string?)"A"),
                1 => ("A", null),
                2 or 3 => ("A", "B"),
                _ => ("B", "A"),
            };
            var fault = faults && random.Next(10) == 0 ? (FaultEnum)random.Next(1, 4) : FaultEnum.None;
            var (outcome, _) = await cluster.Nodes[caller % 2].MoveAsync(product, from, to, random.Next(1, 25), fault);
            outcomes.AddOrUpdate(outcome, 1, (_, seen) => seen + 1);
            if (outcome == OutcomeEnum.NotSaved)
            {
                await Task.Delay(10);
            }
        }
    })).ToList();

    var (restarts, ended) = (0, 0);
    if (faults)
    {
        for (var step = 1; !end.IsCancellationRequested; step++)
        {
            await Task.Delay(300);
            await cluster.Tables.EndConnectionAsync();
            ended++;
            if (step % 8 == 0)
            {
                await cluster.RestartMasterAsync();
                restarts++;
            }
        }
    }

    await Task.WhenAll(callers);
    var counters = cluster.Counters;
    Console.WriteLine($"  outcomes: {string.Join(", ", outcomes.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key} {pair.Value:N0}"))}");
    Console.WriteLine($"  failures: {string.Join(", ", cluster.Counters.Failures.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key} {pair.Value:N0}"))}");
    Console.WriteLine($"  faults: master restarted {restarts}, connections ended {ended}");
    Console.WriteLine($"  commits {counters.Commits:N0}; the other node was still behind at that moment: {counters.OtherNodeBehindAtCommit:N0}");
    Console.WriteLine($"  locks granted and compared with the table {counters.Grants:N0}; memory behind the table: {counters.StaleAtGrant:N0}");
    Console.WriteLine($"  stopped by the version {counters.Conflicts:N0}, wrong refusals prevented {counters.WrongRefusalsPrevented:N0}");
    var agrees = await cluster.AuditAsync();
    Console.WriteLine(agrees ? "  ALL AGREE" : "  WRONG");
    return agrees ? 0 : 1;
}

// 50,000 products in two places. Every caller starts its next operation as soon as the last one is done.
async Task<int> MeasureAsync()
{
    await using var cluster = await Cluster.OpenAsync(connectionString, 50_000, checkVersion: true, compareWithTable: false);
    await RunAsync("warm-up", 15, 50_000, 0, 3);
    await RunAsync("1 caller", 1, 50_000, 0, seconds);
    await RunAsync("15 callers, any of 50,000 products", 15, 50_000, 0, seconds);
    await RunAsync("15 callers, one and the same product", 15, 1, 0, seconds);
    await RunAsync("15 callers, any product, with 2 reading threads", 15, 50_000, 2, seconds);
    await cluster.Tables.IndexEntriesAsync();
    return await cluster.AuditAsync() ? 0 : 1;

    async Task RunAsync(string name, int callers, int products, int readers, int length)
    {
        using var end = new CancellationTokenSource(TimeSpan.FromSeconds(length));
        var all = new ConcurrentBag<OperationTimes>();
        var failed = 0;
        var reads = 0L;
        var readerThreads = Enumerable.Range(0, readers).Select(reader => Task.Factory.StartNew(() =>
        {
            var random = new Random(reader);
            var count = 0L;
            while (!end.IsCancellationRequested)
            {
                cluster.Nodes[reader % 2].Get($"p{random.Next(1, 50_001)}/A");
                count++;
            }

            Interlocked.Add(ref reads, count);
        }, TaskCreationOptions.LongRunning)).ToList();

        var started = Stopwatch.GetTimestamp();
        await Task.WhenAll(Enumerable.Range(0, callers).Select(caller => Task.Run(async () =>
        {
            var random = new Random(caller);
            while (!end.IsCancellationRequested)
            {
                var (from, to) = random.Next(2) == 0 ? ("A", "B") : ("B", "A");
                var (outcome, times) = await cluster.Nodes[caller % 2].MoveAsync($"p{random.Next(1, products + 1)}", from, to, 1, FaultEnum.None);
                if (outcome is OutcomeEnum.Done)
                {
                    all.Add(times);
                }
                else if (outcome is not OutcomeEnum.Refused)
                {
                    Interlocked.Increment(ref failed);
                }
            }
        })));
        var elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
        await Task.WhenAll(readerThreads);
        if (name == "warm-up")
        {
            return;
        }

        Console.WriteLine($"{name}: {all.Count / elapsed:N0} operations a second, failed {failed}" + (readers > 0 ? $", {reads / elapsed:N0} reads a second" : ""));
        Show("total", times => times.Total);
        Show("lock and memory", times => times.Lock);
        Show("transaction", times => times.Save);
        Show("seen on this node", times => times.Visible);

        void Show(string part, Func<OperationTimes, TimeSpan> of)
        {
            var sorted = all.Select(times => of(times).TotalMilliseconds).Order().ToArray();
            Console.WriteLine($"    {part,-18} p50 {At(0.5),7:N1} ms   p99 {At(0.99),7:N1} ms   longest {sorted[^1],7:N1} ms");

            double At(double share) => sorted[(int)((sorted.Length - 1) * share)];
        }
    }
}
