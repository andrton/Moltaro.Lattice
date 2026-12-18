using Moltaro.Lattice.Access;
using Account = Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.Probes.LedgerSchema.Account;
using Entry = Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.Probes.LedgerSchema.Entry;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.Probes;

// Rounds of random writes, checkpoints with writes before their copy, at their saves and at their move, some
// of them failing at a save or at the move, and a reopen after each round. The reopened master must show
// exactly what the master showed before its close: every entity with its revision, every index answer
// and the position. Each seed is deterministic: the writes and the hooks run one at a time.
public sealed class RandomCheckpointProbes
{
    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 16)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task A_reopened_master_shows_exactly_what_it_committed_whatever_writes_race_its_checkpoints(int seed)
    {
        var random = new Random(seed);
        var provider = new ControlledProvider();
        RandomWrites? writes = null;
        string? expected = null;
        for (var round = 0; round < 6; round++)
        {
            await using var master = await CheckpointMaster.OpenAsync(provider, round == 0 ? LedgerSchema.Schema : null,
                batchRoots: 1 + random.Next(3), beforeCopy: async _ =>
                {
                    for (var step = random.Next(3); step > 0; step--)
                    {
                        await writes!.StepAsync();
                    }
                });

            if (expected is not null)
            {
                Assert.Equal(expected, Snapshot(master));
            }

            writes = new RandomWrites(master, random);
            await writes.UniqueValueHeldTwiceIsRefusedAsync();
            await writes.StepsAsync(random.Next(30));
            for (var checkpoint = 0; checkpoint < 2; checkpoint++)
            {
                var first = provider.Saves.Count;
                var failingSave = random.Next(4) == 0 ? random.Next(4) : -1;
                var failingMove = random.Next(6) == 0;
                provider.Saving = async (saves, _) =>
                {
                    if (random.Next(2) == 0)
                    {
                        await writes.StepAsync();
                    }

                    if (saves - first == failingSave)
                    {
                        throw new LatticeException(LatticeErrorEnum.Unavailable, "The save failed.");
                    }
                };
                provider.Moving = async _ =>
                {
                    await writes.StepAsync();
                    if (failingMove)
                    {
                        throw new LatticeException(LatticeErrorEnum.Unavailable, "The move failed.");
                    }
                };

                try
                {
                    await master.CheckpointAsync();
                }
                catch (LatticeException failure) when (failure.Error == LatticeErrorEnum.Unavailable)
                {
                    Assert.True(failingSave >= 0 || failingMove, failure.Message);
                }

                provider.Saving = null;
                provider.Moving = null;
                await writes.StepsAsync(random.Next(10));
            }

            expected = Snapshot(master);
        }

        await using var last = await CheckpointMaster.ReopenAsync(provider);
        Assert.Equal(expected, Snapshot(last));
    }

    private static string Snapshot(EngineDatabase master)
    {
        var lines = new List<string> { $"position {master.Position.Sequence}" };
        var accounts = master.Set<Account>();
        foreach (var account in accounts.Enumerate().OrderBy(account => account.Id, StringComparer.OrdinalIgnoreCase))
        {
            Assert.True(accounts.TryGet(account.Id, out _, out var revision));
            lines.Add($"account {account.Id} {account.Email ?? "-"} {account.Note.Length}:{account.Note[..Math.Min(8, account.Note.Length)]} {revision}");
        }

        foreach (var email in RandomWrites.Emails.OfType<string>())
        {
            var holders = accounts.Index("ByEmail").Find(IndexKey.Equal(email.ToUpperInvariant())).Select(account => account.Id);
            lines.Add($"email {email}: {string.Join(",", holders.Order(StringComparer.Ordinal))}");
        }

        var entries = master.Set<Entry>();
        foreach (var entry in entries.Enumerate().OrderBy(entry => entry.Id))
        {
            Assert.True(entries.TryGet(entry.Id, out _, out var revision));
            lines.Add($"entry {entry.Id} {entry.Owner ?? "-"} {entry.Amount} {revision}");
        }

        foreach (var owner in RandomWrites.Names)
        {
            var held = entries.Index("ByOwner").Find(IndexKey.Equal(owner)).Select(entry => entry.Id);
            lines.Add($"owner {owner}: {string.Join(",", held.Order())}");
        }

        return string.Join('\n', lines);
    }

    // Writes chosen by the random source, each refused or committed; a refusal changes nothing.
    private sealed class RandomWrites(EngineDatabase master, Random random)
    {
        public static readonly string[] Names = ["ada", "grace", "linus", "alan", "barbara", "edsger", "donald", "ken"];

        public static readonly string?[] Emails = ["a@x", "b@x", "c@x", "d@x", null];

        private int _notes;

        private ILatticeSet<Account> Accounts => master.Set<Account>();

        private ILatticeSet<Entry> Entries => master.Set<Entry>();

        public async Task StepsAsync(int count)
        {
            for (var step = 0; step < count; step++)
            {
                await StepAsync();
            }
        }

        public async Task StepAsync()
        {
            try
            {
                switch (random.Next(10))
                {
                    case 0:
                    case 1:
                        await Accounts.InsertAsync(NewAccount(Name()));
                        break;
                    case 2:
                        await Accounts.ReplaceAsync(NewAccount(Name()));
                        break;
                    case 3:
                        await Accounts.DeleteAsync(Spell(Name()));
                        break;
                    case 4:
                        var update = Accounts.CreateUpdate(Spell(Name()));
                        if (random.Next(2) == 0)
                        {
                            update.Assign("Email", Email());
                        }
                        else
                        {
                            update.Assign("Note", Note());
                        }

                        await update.CommitAsync();
                        break;
                    case 5:
                        await Entries.UpsertAsync(NewEntry(random.Next(1, 9)));
                        break;
                    case 6:
                        await Entries.DeleteAsync((long)random.Next(1, 9));
                        break;
                    case 7:
                    case 8:
                        await BatchAsync();
                        break;
                    default:
                        // A delete, then the same key again in another spelling.
                        var name = Name();
                        await Accounts.DeleteAsync(Spell(name));
                        await Accounts.InsertAsync(NewAccount(name));
                        break;
                }
            }
            catch (LatticeException refused) when (refused.Error is LatticeErrorEnum.DuplicateKey or LatticeErrorEnum.NotFound
                or LatticeErrorEnum.UniqueConstraintViolation or LatticeErrorEnum.UpdateTargetMissing)
            {
            }
        }

        // An account that takes an email another account holds is refused, also right after a reopen.
        public async Task UniqueValueHeldTwiceIsRefusedAsync()
        {
            var holder = Accounts.Enumerate().FirstOrDefault(account => account.Email is not null);
            if (holder is null)
            {
                return;
            }

            var taken = new Account { Id = "newcomer", Email = holder.Email!.ToUpperInvariant(), Note = "" };
            var refusal = await Assert.ThrowsAsync<LatticeException>(() => Accounts.InsertAsync(taken).AsTask());
            Assert.Equal(LatticeErrorEnum.UniqueConstraintViolation, refusal.Error);
        }

        // Two accounts and an entry of distinct keys, each inserted, replaced or deleted, in one batch.
        private async Task BatchAsync()
        {
            using var batch = master.CreateWriteBatch();
            foreach (var name in Names.OrderBy(_ => random.Next()).Take(2))
            {
                switch (random.Next(3))
                {
                    case 0:
                        batch.Insert(NewAccount(name));
                        break;
                    case 1:
                        batch.Replace(NewAccount(name));
                        break;
                    default:
                        batch.Delete<Account, string>(Spell(name));
                        break;
                }
            }

            var id = random.Next(1, 9);
            if (random.Next(2) == 0)
            {
                batch.Upsert(NewEntry(id));
            }
            else
            {
                batch.Delete<Entry, long>((long)id);
            }

            await batch.CommitAsync();
        }

        private string Name() => Names[random.Next(Names.Length)];

        private string Spell(string text) =>
            new([.. text.Select(letter => random.Next(2) == 0 ? char.ToUpperInvariant(letter) : letter)]);

        private string? Email() => Emails[random.Next(Emails.Length)] is { } email ? Spell(email) : null;

        // A note of no, a few, a few hundred or several thousand characters, each distinct.
        private string Note()
        {
            var length = random.Next(4) switch { 0 => 0, 1 => 8, 2 => 600, _ => 9000 };
            var mark = (_notes++).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return length == 0 ? "" : mark.PadRight(length, 'n');
        }

        private Account NewAccount(string name) => new() { Id = Spell(name), Email = Email(), Note = Note() };

        private Entry NewEntry(int id) => new()
        {
            Id = id,
            Owner = random.Next(3) == 0 ? null : Names[random.Next(Names.Length)],
            Amount = random.Next(1000),
        };
    }
}
