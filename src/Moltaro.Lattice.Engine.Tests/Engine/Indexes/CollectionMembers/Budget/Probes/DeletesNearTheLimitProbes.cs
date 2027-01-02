using System.Globalization;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Lanes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Budget.Probes;

// Writes drawn by a seed beside a small limit, of entities with none to 150 members, refused, cancelled and failed at every
// point, before and after a recovery: a single delete always commits (docs/decisions/write-admission.md, "Master writes under
// memory pressure"), the indexes hold what the model (CodedModel) does, and the memory is what the database holds.
// LATTICE_PROBE_SEEDS gives the seeds of a long run, LATTICE_PROBE_FIRST_SEED the first and LATTICE_PROBE_STEPS the writes of each.
public sealed class DeletesNearTheLimitProbes(ITestOutputHelper output)
{
    private const int Region = Arena.MaxBlockSize;

    private const long FirstFiller = 1_000_000;

    private static readonly int Seeds = LongRun.Number("LATTICE_PROBE_SEEDS", 4);

    private static readonly int FirstSeed = LongRun.Number("LATTICE_PROBE_FIRST_SEED", 1);

    private static readonly int Steps = LongRun.Number("LATTICE_PROBE_STEPS", 160);

    [Fact]
    public async Task Every_single_delete_commits_after_any_writes_beside_the_limit_and_the_memory_is_what_the_database_holds()
    {
        await EverySeedAsync(expectsWhole: false);
    }

    // The same writes, and after every drain the arena holds two blocks for each member of the largest entity of each index.
    [Fact]
    public async Task Blocks_held_for_one_delete_are_whole_after_any_writes_beside_the_limit_once_what_is_retired_is_free()
    {
        await EverySeedAsync(expectsWhole: true);
    }

    private async Task EverySeedAsync(bool expectsWhole)
    {
        var failures = new List<string>();

        foreach (var seed in Enumerable.Range(FirstSeed, Seeds))
        {
            var run = new Run(seed, expectsWhole);
            var failure = await Record.ExceptionAsync(run.RunAsync);
            output.WriteLine($"{run}");

            if (failure is not null)
            {
                failures.Add($"{run}{Environment.NewLine}{failure}");
            }
        }

        Assert.True(failures.Count == 0, $"{failures.Count} of {Seeds} seeds failed.{Environment.NewLine}{string.Join(Environment.NewLine + Environment.NewLine, failures)}");
    }

    private sealed class Run(int seed, bool expectsWhole)
    {
        private readonly Random _random = new(seed);

        private readonly CodedModel _model = new(new Random(seed));

        private readonly HashSet<long> _fillers = [];

        private readonly ControlledProvider _provider = new();

        private CountingNativeAllocator _allocator = new();

        private EngineDatabase _database = null!;

        private IDisposable? _holder;

        private long _nextFiller = FirstFiller;

        private int _step;

        private string _doing = "opens";

        // How often each of these happened, as the output tells: a run without refusals says nothing.
        private int _commits;

        private int _refusals;

        private int _cancelled;

        private int _failedAllocations;

        private int _deletes;

        private int _shortages;

        private string _firstShortage = "";

        private string _reopened = "";

        public async Task RunAsync()
        {
            // By turns the arena alone is small, or the budget with all in it.
            var byBudget = seed % 2 == 0;
            var regions = _random.Next(12, 20);
            await OpenAsync(LimitsOf(byBudget, regions), CodedSchema.Schema);

            try
            {
                await WriteAsync();
                await EmptyAsync(keeps: 12);

                // By turns the next open reads the journal or the base that a checkpoint saved.
                await CloseAsync();
                _model.Reopened();

                if (seed % 4 < 2)
                {
                    await CheckpointAsync();
                }

                await ReopenAsync(byBudget, regions);
                Check();
                await WriteAsync();
                await EmptyAsync(keeps: 0);
            }
            finally
            {
                _holder?.Dispose();
                await _database.DisposeAsync().AsTask().WaitAsync(Bound);
            }

            Assert.Equal(0, _database.Budget.Charged);
            _allocator.ExpectEverythingReturned();
        }

        public override string ToString() =>
            $"Seed {seed}, step {_step}, {_doing}: {_commits} commits, {_deletes} of them single deletes, {_refusals} refusals, {_cancelled} cancelled, {_failedAllocations} failed by the allocator, {_shortages} checks with another number of blocks held than a delete needs{_firstShortage}{_reopened}.";

        private static ArenaOptions LimitsOf(bool byBudget, int regions) => new()
        {
            SegmentSize = Region,
            MemoryLimit = byBudget ? (regions * (long)Region) + (512 * 1024) : 32L * 1024 * 1024,
            NativeCapacityLimit = byBudget ? null : regions * (long)Region,
            ReservedSegments = 0,
        };

        private async Task OpenAsync(ArenaOptions arena, LatticeSchema? schema)
        {
            _allocator = new CountingNativeAllocator();
            _database = EngineDatabase.Create(_provider.Options(schema), new EngineTestInputs { Arena = arena, Allocator = _allocator, DisableBackgroundMaintenance = true });
            await _database.OpenAsync().AsTask().WaitAsync(Bound);
        }

        // An open may need a higher limit than the one the data were written under (docs/design/index-access.md): the first that
        // is enough, a few regions at a time, so that little is left beside the data. One refused gives back all it took.
        private async Task ReopenAsync(bool byBudget, int written)
        {
            for (var regions = written; ; regions += 4)
            {
                _doing = $"opens again with {regions} regions, {written} before";
                var refusal = await Record.ExceptionAsync(() => OpenAsync(LimitsOf(byBudget, regions), schema: null));

                if (refusal is null)
                {
                    _reopened = $", opened again with {regions} regions after {written}";
                    return;
                }

                Assert.True(refusal is LatticeException { Error: LatticeErrorEnum.Unavailable } && refusal.Message.Contains("available memory", StringComparison.Ordinal) && regions < 10 * written, $"The open with {regions} regions failed: {refusal}");
                await _database.DisposeAsync().AsTask().WaitAsync(Bound);
                Assert.Equal(0, _database.Budget.Charged);
                _allocator.ExpectEverythingReturned();
            }
        }

        private async Task CloseAsync()
        {
            await _database.CloseAsync().AsTask().WaitAsync(Bound);
            Assert.Equal(0, _database.Budget.Charged);
            _allocator.ExpectEverythingReturned();
        }

        // An instance with room for all saves the base at its close.
        private async Task CheckpointAsync()
        {
            await using var database = EngineDatabase.Create(_provider.Options(), new EngineTestInputs());
            await database.OpenAsync().AsTask().WaitAsync(Bound);
            await database.CloseAsync().AsTask().WaitAsync(Bound);
        }

        private async Task WriteAsync()
        {
            for (var step = 0; step < Steps; step++)
            {
                _step++;
                await NextAsync();

                if (step % 20 == 19)
                {
                    Check();
                }
            }

            _holder?.Dispose();
            _holder = null;
            Check();
        }

        private async Task NextAsync()
        {
            var drawn = _random.Next(100);

            switch (drawn)
            {
                case < 30:
                    await ChangeAsync(CancellationToken.None);
                    break;

                case < 45 when _model.Entities.Count > 0:
                    await DeleteAsync(_model.AnyId());
                    break;

                case < 62:
                    _doing = "fills the arena";
                    await FillAsync(_random.Next(4) == 0 ? int.MaxValue : _random.Next(1, 40), AnyTag());
                    break;

                case < 72 when _fillers.Count > 0:
                    await DeleteFillersAsync(_random.Next(1, 30));
                    break;

                case < 78:
                    _doing = "drains";
                    _database.DrainRetired();
                    break;

                case < 84 when _model.Entities.Count > 0:
                    await CancelAsync();
                    break;

                case < 90:
                    _allocator.FailAt = _allocator.Requests + _random.Next(1, 5);
                    await ChangeAsync(CancellationToken.None);
                    _allocator.FailAt = 0;
                    break;

                default:
                    Hold(_random.Next(3) switch { 0 => HeldInventory.UnitEstimate(1) - 8, 1 => 6_000, _ => 60_000 });
                    break;
            }
        }

        // Leaves that room under the limit, or what there was before.
        private void Hold(long room)
        {
            _doing = "holds memory";

            if (_holder is not null)
            {
                _holder.Dispose();
                _holder = null;
                return;
            }

            if (_database.Counters.MemoryLimit - _database.InspectHeld().Charged > room + 1_024)
            {
                _holder = HeldInventory.LeaveAbout(_database, room, out _);
            }
        }

        // One write of entities, which may be refused and then has done nothing.
        private async Task ChangeAsync(CancellationToken cancellation)
        {
            var coded = _database.Set("Coded");
            var others = _model.Entities.Count > 0;
            var drawn = _random.Next(10);

            if (drawn < 4 || !others)
            {
                var (id, members) = (_model.NewId(), _model.NewMembers());
                _doing = $"inserts {id} of {members.Codes.Count} codes and {members.Words.Count} words";

                if (await CommitsAsync(token => coded.InsertAsync(Of(id, members), token).AsTask(), cancellation))
                {
                    _model.Set(id, members);
                }
            }
            else if (drawn < 6)
            {
                var (id, members) = (_model.AnyId(), _model.NewMembers());
                _doing = $"replaces {id} by {members.Codes.Count} codes and {members.Words.Count} words";

                if (await CommitsAsync(token => coded.ReplaceAsync(Of(id, members), token).AsTask(), cancellation))
                {
                    _model.Set(id, members);
                }
            }
            else if (drawn < 8)
            {
                await UpdateAsync(_model.AnyId(), cancellation);
            }
            else
            {
                await BatchAsync(cancellation);
            }
        }

        private async Task UpdateAsync(long id, CancellationToken cancellation)
        {
            var (codes, words) = (_model.Entities[id].Codes.ToList(), _model.Entities[id].Words.ToList());
            var update = _database.Set("Coded").CreateUpdate(id);

            if (codes.Count > 0 && _random.Next(2) == 0)
            {
                var place = _random.Next(codes.Count);
                codes.RemoveAt(place);
                update.ListRemove("Codes", place);
            }

            for (var added = _random.Next(4); added > 0; added--)
            {
                codes.Add(_model.NextCode());
                update.ListAppend("Codes", codes[^1]);
            }

            words.Add(_model.NextWord());
            update.ListAppend("Words", words[^1]);
            _doing = $"updates {id} to {codes.Count} codes and {words.Count} words";

            if (await CommitsAsync(token => update.CommitAsync(token).AsTask(), cancellation))
            {
                _model.Set(id, (codes, words));
            }
        }

        private async Task BatchAsync(CancellationToken cancellation)
        {
            using var batch = _database.CreateWriteBatch();
            var applied = new List<Action>();
            var written = new HashSet<long>();
            _doing = "commits a batch";

            try
            {
                for (var member = _random.Next(2, 6); member > 0; member--)
                {
                    var id = _random.Next(3) == 0 || _model.Entities.Count == 0 ? _model.NewId() : _model.AnyId();

                    if (!written.Add(id))
                    {
                        continue;
                    }

                    if (_model.Entities.ContainsKey(id) && _random.Next(3) == 0)
                    {
                        batch.Delete("Coded", id);
                        applied.Add(() => _model.Remove(id));
                    }
                    else
                    {
                        var members = _model.NewMembers();
                        batch.Upsert(Of(id, members));
                        applied.Add(() => _model.Set(id, members));
                    }
                }
            }
            catch (LatticeException refusal) when (IsRefusalForMemory(refusal))
            {
                _refusals++;
                return;
            }

            if (await CommitsAsync(token => batch.CommitAsync(token).AsTask(), cancellation))
            {
                applied.ForEach(apply => apply());
            }
        }

        // A read holds what is retired, so that a write without room waits for it: it is cancelled there, and a single delete
        // that waits commits once the read has left.
        private async Task CancelAsync()
        {
            var read = _model.AnyId();
            using var held = await HeldRead.StartAsync(_database, () => _database.Set("Coded").Get(read)?.Get<long>("Id"));
            using var cancellation = new CancellationTokenSource();
            var waits = RefusedWriteWait.Begins(_database);
            var write = Task.Run(() => ChangeAsync(cancellation.Token));

            await Task.WhenAny(waits, write).WaitAsync(Bound);
            await cancellation.CancelAsync();
            await write.WaitAsync(Bound);

            var deleted = _model.AnyIdOrNone();

            if (deleted != 0)
            {
                waits = RefusedWriteWait.Begins(_database);
                var delete = Task.Run(() => DeleteAsync(deleted));
                await Task.WhenAny(waits, delete).WaitAsync(Bound);
                await held.ReleaseAsync();
                await delete.WaitAsync(Bound);
            }
        }

        private async Task DeleteAsync(long id)
        {
            var (codes, words) = _model.Entities[id];
            _doing = $"deletes {id} of {codes.Count} codes and {words.Count} words";
            var failure = await Record.ExceptionAsync(() => _database.Set("Coded").DeleteAsync(id).AsTask().WaitAsync(Bound));

            Assert.True(failure is null, $"{_doing}: a single delete failed. {Memory()}. {failure}");
            _model.Remove(id);
            _deletes++;
            _commits++;
        }

        private async Task FillAsync(int most, int tag)
        {
            var fillers = _database.Set("Filler");
            var filled = 0;

            while (filled < most && filled < 8_000)
            {
                var id = _nextFiller++;

                if (!await CommitsAsync(token => fillers.InsertAsync(new LatticeRecord(fillers.EntityType) { ["Id"] = id, ["Tag"] = id.ToString(CultureInfo.InvariantCulture).PadRight(tag, 't') }, token).AsTask(), CancellationToken.None))
                {
                    break;
                }

                _fillers.Add(id);
                filled++;
            }
        }

        private int AnyTag() => _random.Next(5) switch { 0 => 40, 1 => 3_000, _ => FullArena.TagLength };

        private async Task DeleteFillersAsync(int most)
        {
            foreach (var id in _fillers.Take(most).ToList())
            {
                _doing = $"deletes the filler {id}";
                var failure = await Record.ExceptionAsync(() => _database.Set("Filler").DeleteAsync(id).AsTask().WaitAsync(Bound));

                Assert.True(failure is null, $"{_doing}: a single delete failed. {Memory()}. {failure}");
                _fillers.Remove(id);
                _deletes++;
                _commits++;
            }
        }

        // Deletes the entities one by one, the largest first or in any order, each with the arena and the budget full.
        private async Task EmptyAsync(int keeps)
        {
            var largestFirst = _random.Next(2) == 0;
            await FillAsync(int.MaxValue, FullArena.TagLength);
            await FillAsync(int.MaxValue, 40);
            Hold(HeldInventory.UnitEstimate(1) - 8);

            while (_model.Entities.Count > keeps)
            {
                var id = largestFirst ? _model.Entities.MaxBy(entity => entity.Value.Codes.Count + entity.Value.Words.Count).Key : _model.AnyId();
                await DeleteAsync(id);

                if (expectsWhole)
                {
                    ExpectHeldWhole();
                }

                if (_random.Next(3) == 0)
                {
                    await FillAsync(int.MaxValue, AnyTag());
                }
            }

            _holder?.Dispose();
            _holder = null;
            Check();

            if (keeps == 0)
            {
                await DeleteFillersAsync(int.MaxValue);
                Check();
                Assert.Equal(0, IndexContents.Of(_database, "Coded", "ByCode").Nodes + IndexContents.Of(_database, "Coded", "ByWord").Nodes);
            }
        }

        // Whether the write has committed; refused for memory, cancelled or failed by the allocator it has not.
        private async Task<bool> CommitsAsync(Func<CancellationToken, Task> write, CancellationToken cancellation)
        {
            switch (await Record.ExceptionAsync(() => write(cancellation).WaitAsync(Bound)))
            {
                case null:
                    _commits++;
                    return true;

                case LatticeException refusal when IsRefusalForMemory(refusal):
                    _refusals++;
                    return false;

                case OperationCanceledException when cancellation.IsCancellationRequested:
                    _cancelled++;
                    return false;

                case OutOfMemoryException when _allocator.Failed:
                    _failedAllocations++;
                    return false;

                case var failure:
                    throw new InvalidOperationException($"{_doing}: it ended otherwise than a write may. {Memory()}.", failure);
            }
        }

        private void Check()
        {
            var doing = _doing;
            _doing = $"{doing}, checked after it";
            _database.DrainRetired();
            _model.ExpectEntries(_database, $"Seed {seed}, step {_step}");

            foreach (var (id, members) in _model.Entities)
            {
                var stored = _database.Set("Coded").Get(id);
                Assert.Equal(members.Codes, stored!.Get<List<long>>("Codes"));
                Assert.Equal(members.Words, stored.Get<List<string>>("Words"));
            }

            OwnershipAudit.Expect(_database);
            Assert.InRange(_database.InspectHeld().Peak, 0, _database.Counters.MemoryLimit + _database.Budget.DeleteReserve);
            _database.ResetBudgetPeak();
            HeldInventory.ExpectAtRest(_database, _allocator);

            ExpectHeldWhole();
            _doing = doing;
        }

        // Once what is retired is free. Both indexes have nodes of one size, whose class holds its blocks from its first node on.
        private void ExpectHeldWhole()
        {
            _database.DrainRetired();
            var held = _database.HeldNodeBlocks().Sum(blocks => blocks.Held);
            var target = 2 * (_model.MostCodes + _model.MostWords);
            var hasHeldAny = held > 0 || _model.Entities.Values.Any(members => members.Codes.Count + members.Words.Count > 0);

            if (hasHeldAny && held != target)
            {
                _shortages++;
                _firstShortage = _firstShortage.Length > 0 ? _firstShortage : $", the first at the step {_step}: {held} of {target}, {Memory()}";
                Assert.False((expectsWhole && held < target) || held > (_cancelled + _failedAllocations == 0 ? target : 2 * _model.MostTried), $"{_doing}: {held} blocks are held for one delete, and the largest entity of {_model.MostCodes} codes and {_model.MostWords} words needs {target}. {Memory()}.");
            }
        }

        private string Memory()
        {
            var held = _database.InspectHeld();

            return $"Held {string.Join(", ", _database.HeldNodeBlocks())}, in the pools {_database.ReservedNodeBytes()} bytes, {held.GrantedSegments} segments, {_database.Counters.Arena}, {_database.Counters.MemoryLimit - held.Charged} bytes left under the limit, the largest entity so far of {_model.MostCodes} codes and {_model.MostWords} words";
        }

        private LatticeRecord Of(long id, (List<long> Codes, List<string> Words) members)
        {
            _model.Try(members);

            return CodedSchema.RecordOf(_database, id, members.Codes, members.Words);
        }

        private static bool IsRefusalForMemory(LatticeException refusal) => refusal.Error == LatticeErrorEnum.WriteRejected && refusal.Limit == LatticeLimitEnum.Memory;
    }
}
