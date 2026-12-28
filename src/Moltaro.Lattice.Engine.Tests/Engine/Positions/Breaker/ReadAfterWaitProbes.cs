using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Positions.Breaker;

// Probes of the breaker against "once a wait has succeeded, the reads that follow on this node see that position
// or a later one" (docs/work/epic-1/sprints/s33f.md, "Contract of part 5", "Positions"), now that a read by key
// looks a key up once (docs/design/arena-protocol.md, "What a read sees"): while a master inserts keys in
// single writes and batches of up to 64, and deletes, re-inserts and grows other entities, readers on the master
// and on a child that applies it all read every key whose insert the node has reached, by key, through the
// index and by enumeration. The primary index grows many times on both nodes meanwhile.
public sealed class ReadAfterWaitProbes
{
    private const int Keys = 40_000;

    private const int ScratchKeys = 512;

    private static LatticeSchema Schema { get; } = LatticeSchema.Compile("""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Entry",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Name", "Type": "String" },
                { "Id": 3, "Name": "Data", "Type": "Binary", "Nullable": true }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByName", "Fields": [2] } ]
            }
          ]
        }
        """);

    [Fact]
    public async Task Reads_on_a_master_and_a_child_find_every_key_inserted_up_to_the_position_they_reached_while_writes_go_on()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);

        // The sequence at which each key was inserted, 0 until its write returned.
        var insertedAt = new long[Keys + 1];
        var written = 0;
        var last = new StrongBox<LatticePosition>(master.Position);
        var failures = new ConcurrentQueue<string>();
        using var stop = new CancellationTokenSource();

        var writer = OwnThread.Run(() =>
        {
            try
            {
                WriteAll(master, insertedAt, value => Volatile.Write(ref written, value), position => Volatile.Write(ref last, new StrongBox<LatticePosition>(position)));
            }
            finally
            {
                stop.Cancel();
            }
        });

        var readers = new List<Task>();
        for (var reader = 0; reader < 3; reader++)
        {
            var seed = reader;
            var node = reader == 0 ? master : child;
            readers.Add(Task.Factory.StartNew(() => ReadByKeyAndIndex(node, insertedAt, () => Volatile.Read(ref written), seed, failures, stop.Token),
                TaskCreationOptions.LongRunning));
        }

        readers.Add(OwnThread.Run(() => Enumerate(child, insertedAt, () => Volatile.Read(ref written), () => Volatile.Read(ref last).Value, failures, stop.Token)));

        await writer.WaitAsync(TimeSpan.FromMinutes(5));
        await Task.WhenAll(readers).WaitAsync(TestWait.Bound);

        await child.WaitForPositionAsync(master.Position);
        var entries = child.Set("Entry");
        for (var key = 1; key <= Keys; key++)
        {
            if (entries.Get((long)key) is null)
            {
                failures.Enqueue($"The child misses the key {key} after it reached the position of the master.");
            }
        }

        Assert.True(failures.IsEmpty, $"{failures.Count} misses, the first: {string.Join(Environment.NewLine, failures.Take(10))}");
    }

    // Inserts the keys 1 to Keys in order, alone or in batches, and between them deletes, inserts and grows the
    // scratch entities, whose keys are negative, so that the index both grows and has free words to reuse.
    private static void WriteAll(EngineDatabase master, long[] insertedAt, Action<int> reached, Action<LatticePosition> last)
    {
        var entries = master.Set("Entry");
        var random = new Random(33);
        var key = 1;

        while (key <= Keys)
        {
            var count = random.Next(4) == 0 ? random.Next(2, 65) : 1;
            count = Math.Min(count, Keys - key + 1);
            LatticeWriteResult result;
            if (count == 1)
            {
                result = OwnThread.Wait(entries.InsertAsync(EntryOf(entries, key, null)));
            }
            else
            {
                using var batch = master.CreateWriteBatch();
                for (var member = 0; member < count; member++)
                {
                    batch.Insert(EntryOf(entries, key + member, null));
                }

                // A scratch entity changes in the same batch, so that the batch has a delete or a replace too.
                var scratch = -random.Next(1, ScratchKeys);
                if (entries.Get((long)scratch) is null)
                {
                    batch.Insert(EntryOf(entries, scratch, new byte[random.Next(0, 300)]));
                }
                else
                {
                    batch.Delete(EntryOf(entries, scratch, null));
                }

                result = OwnThread.Wait(batch.CommitAsync());
            }

            for (var member = 0; member < count; member++)
            {
                Volatile.Write(ref insertedAt[key + member], (long)result.Position.Sequence);
            }

            key += count;
            reached(key - 1);
            last(result.Position);

            var churn = -random.Next(1, ScratchKeys);
            if (entries.Get((long)churn) is null)
            {
                OwnThread.Wait(entries.InsertAsync(EntryOf(entries, churn, new byte[random.Next(0, 300)])));
            }
            else if (random.Next(2) == 0)
            {
                OwnThread.Wait(entries.DeleteAsync((long)churn));
            }
            else
            {
                OwnThread.Wait(entries.ReplaceAsync(EntryOf(entries, churn, new byte[random.Next(0, 2000)])));
            }
        }
    }

    // Reads keys whose insert the node has reached: the position is read first, then only the keys inserted at
    // or before it are looked up, by key and through the index.
    private static void ReadByKeyAndIndex(EngineDatabase node, long[] insertedAt, Func<int> written, int seed,
        ConcurrentQueue<string> failures, CancellationToken stop)
    {
        var entries = node.Set("Entry");
        var byName = entries.Index("ByName");
        var random = new Random(seed);
        var round = 0;

        while (!stop.IsCancellationRequested && failures.Count < 100)
        {
            var reached = (long)node.Position.Sequence;
            var upTo = written();
            if (upTo == 0)
            {
                Thread.Yield();
                continue;
            }

            for (var read = 0; read < 32; read++)
            {
                // Mostly the newest keys, which the node has just applied.
                var key = random.Next(2) == 0 ? Math.Max(1, upTo - random.Next(64)) : random.Next(1, upTo + 1);
                var at = Volatile.Read(ref insertedAt[key]);
                if (at == 0 || at > reached)
                {
                    continue;
                }

                if (entries.Get((long)key) is null)
                {
                    failures.Enqueue($"{Role(node)}: the key {key}, inserted at {at}, is missing by key at the position {reached}.");
                }

                if (round % 4 == 0 && !byName.Find(IndexKey.Equal(NameOf(key))).Any())
                {
                    failures.Enqueue($"{Role(node)}: the key {key}, inserted at {at}, is missing in the index at the position {reached}.");
                }

                if (round % 4 == 2 && byName.Find(IndexKey.Equal(NameOf(key)), new LatticeFindOptions { Limit = 1 }).Items.Count == 0)
                {
                    failures.Enqueue($"{Role(node)}: the key {key}, inserted at {at}, is missing in a search with options at the position {reached}.");
                }
            }

            round++;
        }
    }

    // Waits for the position of the last write, then enumerates the child: every key inserted up to it is there.
    private static void Enumerate(EngineDatabase child, long[] insertedAt, Func<int> written, Func<LatticePosition> last,
        ConcurrentQueue<string> failures, CancellationToken stop)
    {
        var entries = child.Set("Entry");
        while (!stop.IsCancellationRequested && failures.Count < 100)
        {
            var position = last();
            var upTo = written();
            if (upTo == 0)
            {
                Thread.Yield();
                continue;
            }

            OwnThread.Wait(child.WaitForPositionAsync(position, TestWait.Bound));
            var reached = (long)child.Position.Sequence;
            var seen = new HashSet<long>();
            foreach (var record in entries.Enumerate())
            {
                seen.Add((long)record["Id"]!);
            }

            for (var key = 1; key <= upTo; key++)
            {
                var at = Volatile.Read(ref insertedAt[key]);
                if (at != 0 && at <= reached && !seen.Contains(key))
                {
                    failures.Enqueue($"Child: the key {key}, inserted at {at}, is missing in an enumeration begun at the position {reached}.");
                }
            }
        }
    }

    private static string Role(EngineDatabase node) => node.Follower is null ? "Master" : "Child";

    private static string NameOf(long key) => $"entry {key}";

    private static LatticeRecord EntryOf(ILatticeSet entries, long key, byte[]? data) =>
        new(entries.EntityType) { ["Id"] = key, ["Name"] = NameOf(key), ["Data"] = data };
}
