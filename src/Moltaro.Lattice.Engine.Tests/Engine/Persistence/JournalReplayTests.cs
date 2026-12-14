using System.Buffers;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.PartialUpdates;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

public sealed class JournalReplayTests
{
    [Fact(Skip = PersistenceSkip.DurableCommit)]
    public async Task The_first_child_and_the_reopened_master_see_the_same_complete_batch_and_no_op_position()
    {
        var provider = new ControlledProvider();
        LatticeRevision first;
        LatticeRevision second;
        LatticePosition position;
        var data = new byte[TransferBuffer.PieceSize + 1];
        data[^1] = 123;
        await using (var master = await LatticeDatabase.OpenAsync(provider.Options(UpdateSchema.Schema)))
        {
            var items = master.Set<UpdateItem>();
            var ada = UpdateSchema.Item("Ada");
            ada.Data = data;
            await items.InsertAsync(ada);
            await items.InsertAsync(UpdateSchema.Item("Grace"));

            // A unique value changes owners twice, and an absent delete leaves a
            // gap in the original member numbers that form the two revisions.
            using var batch = master.CreateWriteBatch();
            var update = master.Set("Item").CreateUpdate("ADA");
            update.Assign("Login", "Grace");
            update.Assign("Home.City", "Łódź");
            update.ListAppend("Scores", 30);
            batch.Update(update);
            batch.Delete("Item", "absent");
            var replacement = UpdateSchema.Item("GRACE");
            replacement.Login = "Ada";
            replacement.Home = null;
            batch.Replace(replacement);
            var committed = await batch.CommitAsync();
            Assert.Equal(3UL, committed.Position.Sequence);
            Assert.True(items.TryGet("ada", out _, out first));
            Assert.True(items.TryGet("grace", out _, out second));
            Assert.NotEqual(first, second);

            var noop = await items.DeleteAsync("absent");
            Assert.False(noop.Changed);
            position = noop.Position;
            Assert.Equal(4UL, position.Sequence);
            Assert.Equal(2, provider.Head.LastRootId);
            Assert.Equal(4, provider.Journal.Count);
            Assert.Equal(committed.OperationId, provider.Journal[2].OperationId);
            Assert.Equal(noop.OperationId, provider.Journal[3].OperationId);
        }

        // Split the header, a large value and the digest. The provider may
        // overwrite all three as soon as the engine advances its enumerator.
        using var buffer = new TransferBuffer();
        var entry = provider.Journal[0];
        var bytes = entry.Effects.ToArray();
        buffer.Write(bytes.AsSpan(0, 1));
        buffer.GetSpan(TransferBuffer.PieceSize);
        buffer.Write(bytes.AsSpan(1, bytes.Length - 2));
        buffer.GetSpan(TransferBuffer.PieceSize);
        buffer.Write(bytes.AsSpan(^1));
        provider.Journal[0] = entry with { Effects = buffer.Sequence };

        await using var reopened = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            PersistenceProvider = provider,
            ListenUri = MasterAndChild.Loopback,
        }, new EngineTestInputs());
        await reopened.OpenAsync();
        foreach (var piece in buffer.Pieces)
        {
            piece.Bytes.AsSpan().Clear();
        }

        Check(reopened);
        await using var child = await ReplicationNodes.OpenChildAsync(reopened.ListenUri!);
        Check(child);
        var handshake = await Handshake.RecordAsync(reopened);
        Assert.Equal(new Guid(provider.Catalog.Span.Slice(4, 16), bigEndian: true), handshake.Master.DatabaseId);
        Assert.Equal(position.History, handshake.Master.History);

        var next = await reopened.Set<UpdateItem>().DeleteAsync("ada", first);
        Assert.Equal(position.Sequence + 1, next.Position.Sequence);
        await child.WaitForPositionAsync(next.Position);
        Assert.Null(child.Set("Item").Get("ADA"));

        void Check(ILatticeDatabase database)
        {
            Assert.Equal(position, database.Position);
            var items = database.Set<UpdateItem>();
            Assert.True(items.TryGet("ada", out var ada, out var adaRevision));
            Assert.Equal(first, adaRevision);
            Assert.Equal("Ada", ada.Id);
            Assert.Equal("Grace", ada.Login);
            Assert.Equal("Łódź", ada.Home!.City);
            Assert.Equal("Oslo", ada.Options!["Theme"]!.City);
            Assert.Equal([10, 20, 30], ada.Scores);
            Assert.Contains("Member", ada.Tags!);
            Assert.Equal(data, ada.Data);
            Assert.Equal("shared label", ada.Label);
            Assert.True(items.TryGet("grace", out var grace, out var graceRevision));
            Assert.Equal(second, graceRevision);
            Assert.Equal("Grace", grace.Id);
            Assert.Null(grace.Home);
            Assert.Equal("Grace", Assert.Single(items.Index("ByLogin").Find(IndexKey.Equal("ada"))).Id);
            Assert.Equal("Ada", Assert.Single(items.Index("ByCity").Find(IndexKey.Equal("Łódź"))).Id);
            Assert.Empty(items.Index("ByCity").Find(IndexKey.Equal("Oslo")));
        }
    }

    [Fact(Skip = PersistenceSkip.DurableCommit)]
    public async Task Deleted_lifetimes_still_count_and_a_reinsertion_after_reopen_gets_a_new_stored_id()
    {
        var provider = new ControlledProvider();
        await using (var master = await LatticeDatabase.OpenAsync(provider.Options(UpdateSchema.Schema)))
        {
            using var batch = master.CreateWriteBatch();
            batch.Insert(UpdateSchema.Item("a"));
            batch.Insert(UpdateSchema.Item("b"));
            await batch.CommitAsync();
            await master.Set("Item").DeleteAsync("B");
            Assert.Equal(2, provider.Head.LastRootId);
        }

        await using (var master = await LatticeDatabase.OpenAsync(provider.Options()))
        {
            Assert.Equal(1, StoredId(master, "a"));
            Assert.Null(master.Set("Item").Get("b"));
            await master.Set<UpdateItem>().UpsertAsync(UpdateSchema.Item("B"));
            await master.Set<UpdateItem>().ReplaceAsync(UpdateSchema.Item("A"));
            Assert.Equal(3, provider.Head.LastRootId);
        }

        await using var reopened = await LatticeDatabase.OpenAsync(provider.Options());
        Assert.Equal(1, StoredId(reopened, "a"));
        Assert.Equal(3, StoredId(reopened, "b"));
        Assert.Equal("B", reopened.Set("Item").Get("b")!["Id"]);

        static long StoredId(ILatticeDatabase database, string id)
        {
            var parts = ((EngineDatabase)database).Parts!;
            var table = parts.Tables.Stored(1);
            Assert.True(table.TryFind(table.Keys.KeyOfText(id), out var handle, out _));
            return parts.Roots.Entry(handle).StoredRootId;
        }
    }

    [Fact(Skip = PersistenceSkip.DurableCommit)]
    public async Task Composite_keys_and_logical_values_keep_their_declared_order_and_representation()
    {
        var schema = LatticeSchema.Compile("""
            {
              "SchemaVersion": 27, "StringEncoding": "Utf16",
              "EntityTypes": [
                {
                  "Id": 1, "Name": "Entry",
                  "Fields": [
                    { "Id": 1, "Name": "Id", "Type": "Guid" },
                    { "Id": 2, "Name": "Name", "Type": "String", "Comparison": "OrdinalIgnoreCase" },
                    { "Id": 3, "Name": "Amount", "Type": "Decimal" },
                    { "Id": 4, "Name": "Time", "Type": "DateTimeOffset" },
                    { "Id": 5, "Name": "Parent", "Type": "Reference", "EntityType": "Entry" }
                  ],
                  "PrimaryKey": [2,1]
                }
              ]
            }
            """);
        var id = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var key = PrimaryKey.Create("lódź", id);
        var parent = PrimaryKey.Create("Branch", Guid.NewGuid());
        var instant = new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.FromHours(2)).AddTicks(1);
        var provider = new ControlledProvider();
        await using (var master = await LatticeDatabase.OpenAsync(provider.Options(schema)))
        {
            var entries = master.Set("Entry");
            var entry = new LatticeRecord(entries.EntityType)
            {
                ["Id"] = id,
                ["Name"] = "Lódź",
                ["Amount"] = -123.4500m,
                ["Time"] = instant,
                ["Parent"] = parent,
            };
            await entries.InsertAsync(entry);
            var journal = Assert.Single(provider.Journal).Effects.ToArray();
            Assert.True(journal.AsSpan().IndexOf(id.ToByteArray(bigEndian: true)) >= 0);
        }

        await using (var reopened = await LatticeDatabase.OpenAsync(provider.Options()))
        {
            var entries = reopened.Set("Entry");
            var entry = entries.Get(key)!;
            Assert.Equal("Lódź", entry["Name"]);
            Assert.Equal(decimal.GetBits(-123.4500m), decimal.GetBits((decimal)entry["Amount"]!));
            Assert.Equal(instant.UtcTicks, ((DateTimeOffset)entry["Time"]!).UtcTicks);
            Assert.Equal(parent, entry["Parent"]);
            OwnershipAudit.Expect((EngineDatabase)reopened);
            await entries.DeleteAsync(key);
        }

        await using var afterDelete = await LatticeDatabase.OpenAsync(provider.Options());
        Assert.Null(afterDelete.Set("Entry").Get(key));
    }
}
