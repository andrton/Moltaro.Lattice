using Moltaro.Lattice.Engine;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// Random masters whose store fails over, at any point of the writes or of a checkpoint, to a standby that lacks any
// number of the last transactions, commits or those of a checkpoint, or nothing. The next master opens and holds what the
// standby held. A master that lost something writes nothing more, also when it lost no commit. One that lost nothing goes
// on, whatever sessions of it end, and no save of its base is refused for a lost leadership.
public sealed class RandomStandbyProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    private const int Masters = 40;

    [PostgreSqlFact]
    public async Task The_next_master_holds_what_the_store_held_after_a_failover_that_lost_transactions_at_any_point()
    {
        var first = Random.Shared.Next(1_000_000);
        await Parallel.ForEachAsync(Enumerable.Range(first, Masters), new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (seed, _) =>
        {
            var steps = new List<string>();
            var failure = await Record.ExceptionAsync(() => new Run(database.ConnectionString, seed, steps).PlayAsync().WaitAsync(TestWait.Bound));
            Assert.True(failure is null, $"Seed {seed}: {string.Join(", ", steps)}: {failure}");
        });
    }

    // One master on a store of its own. The model holds the quantity of each product the next master has to hold.
    private sealed class Run(string connectionString, int seed, List<string> steps)
    {
        private readonly Random _random = new(seed);

        private readonly string _store = $"standby_{seed}";

        private readonly Standby _standby = new(connectionString, $"standby_{seed}");

        private Dictionary<int, int> _model = [];

        private Dictionary<int, int>? _kept;

        private EngineDatabase _master = null!;

        private Func<Task>? _inCheckpoint;

        private bool _failedOver;

        private bool _lost;

        private int _quantity;

        public async Task PlayAsync()
        {
            // Closes its connection with the run.
            await using var standby = _standby;
            var provider = new UnchangedBaseProvider(new LatticePostgreSqlProvider(_standby.ConnectionString, _store), _standby);
            _master = EngineDatabase.Create(new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                PersistenceProvider = provider,
                Schema = DurableSchema.Compile(),
                LeadershipCheckInterval = TimeSpan.FromDays(1),
                CheckpointAge = TimeSpan.FromDays(1),
                PersistenceAttemptTimeout = TestWait.Bound,
            }, new EngineTestInputs
            {
                CheckpointBatchRoots = _random.Next(1, 4),
                DisableBackgroundMaintenance = true,
                BeforeCheckpointRemovals = _ => Interlocked.Exchange(ref _inCheckpoint, null)?.Invoke() ?? Task.CompletedTask,
            });
            try
            {
                await _master.OpenAsync();
                for (var step = _random.Next(6, 26); step > 0 && _master.State == LatticeDatabaseStateEnum.Ready; step--)
                {
                    await StepAsync(_random.Next(10));
                }

                Assert.True(_lost || _master.State == LatticeDatabaseStateEnum.Ready, "A master that lost nothing faulted.");
                steps.Add("close");
            }
            finally
            {
                // It reports a session that ended before it.
                await Record.ExceptionAsync(() => _master.CloseAsync().AsTask());
            }

            Assert.True(provider.Violation is null, provider.Violation);
            var stored = await StoredAsync(connectionString, _store);
            Assert.Equal(_model.OrderBy(item => item.Key), stored.OrderBy(item => item.Key));
        }

        private Task StepAsync(int step) => step switch
        {
            <= 3 => WriteAsync(),
            <= 6 => CheckpointAsync(),
            7 => KeepAsync(),
            8 => FailOverAsync(),
            _ => EndSessionsAsync(),
        };

        private async Task KeepAsync()
        {
            if (!_failedOver)
            {
                steps.Add("keep");
                await _standby.KeepAsync();
                _kept = new(_model);
            }
        }

        private async Task EndSessionsAsync()
        {
            steps.Add("end sessions");
            await _standby.EndSessionsAsync();
        }

        private async Task FailOverAsync()
        {
            if (_failedOver || _kept is null)
            {
                return;
            }

            var held = await _standby.ReadAsync();
            steps.Add($"fail over from {held} to {_standby.Kept}");
            await _standby.FailOverAsync();
            (_failedOver, _lost) = (true, held != _standby.Kept);
            _model = _kept;
        }

        private async Task WriteAsync()
        {
            var items = _master.Set("Item");
            var product = _random.Next(1, 9);
            var kind = _random.Next(4);
            var next = new Dictionary<int, int>(_model);
            var duplicate = kind == 1 && _model.ContainsKey(product);
            _quantity++;
            steps.Add($"write {kind} of {product}");
            using var batch = _master.CreateWriteBatch();
            switch (kind)
            {
                case 0:
                    batch.Delete("Item", Key(product));
                    next.Remove(product);
                    break;
                case 1:
                    batch.Insert(Item(items, product, _quantity));
                    next[product] = _quantity;
                    break;
                default:
                    for (var member = product; member < product + kind; member++)
                    {
                        batch.Upsert(Item(items, member, _quantity));
                        next[member] = _quantity;
                    }

                    break;
            }

            var refused = await Record.ExceptionAsync(() => batch.CommitAsync().AsTask());
            if (refused is null)
            {
                Assert.False(_lost, "A master wrote to a store that lost what it saw confirmed.");
                _model = next;
                return;
            }

            var error = Assert.IsType<LatticeException>(refused).Error;
            Assert.True(_lost || (duplicate && error == LatticeErrorEnum.DuplicateKey),
                $"A master that lost nothing refused a write: {refused}");
        }

        // A checkpoint of a master that lost nothing fails when a call of the base meets an ended session, or when a slow
        // or full computer opens no new connection in time. Another checkpoint then succeeds. UnchangedBaseProvider checks
        // the calls themselves.
        private async Task CheckpointAsync()
        {
            _inCheckpoint = _random.Next(6) switch
            {
                0 => KeepAsync,
                1 => FailOverAsync,
                2 => WriteAsync,
                3 => EndSessionsAsync,
                _ => null,
            };
            for (var attempt = 1; ; attempt++)
            {
                steps.Add("checkpoint");
                var failure = await Record.ExceptionAsync(() => _master.CheckpointAsync());
                if (failure is null || (_lost && failure is LatticeException))
                {
                    return;
                }

                var allowed = failure is OperationCanceledException
                    or LatticeException { Error: LatticeErrorEnum.IndeterminateOutcome or LatticeErrorEnum.Unavailable };
                Assert.True(allowed, failure.ToString());

                // The failed cast is how a check of the provider refuses: of the leadership, of the commits or of the count.
                var refused = failure.InnerException is PostgresException { SqlState: PostgresErrorCodes.InvalidTextRepresentation };
                Assert.False(refused, failure.ToString());
                Assert.True(attempt < 4, $"Four checkpoints failed one after another, the last one with {failure}");
            }
        }
    }
}
