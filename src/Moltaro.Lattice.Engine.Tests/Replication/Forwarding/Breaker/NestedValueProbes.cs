using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Replication.Forwarding.Breaker;

// A forwarded root whose refused value lies below the root, in an owned value, a collection or its records
// (NestedRoot), is not valid as one with a refused value of its own: the connection ends with no reply, nothing is
// executed, and a durable master stays Ready and reopens Ready. The root unchanged is executed, so the value is what
// the master refuses.
public sealed class NestedValueProbes
{
    private static readonly string[] Kinds = ["replace", "upsert", "batch member", "insert"];

    public static IEnumerable<TheoryDataRow<string>> Places => NestedRoot.Places.Select(place => new TheoryDataRow<string>(place));

    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_forwarded_root_with_a_refused_value_below_it_is_not_valid_and_a_durable_master_stays_Ready_and_reopens_Ready(string place)
    {
        var provider = new ControlledProvider();
        var master = await OpenAsync(provider);
        try
        {
            var nested = master.Set("Nested");
            await nested.InsertAsync(NestedRoot.Record(nested.EntityType, "code"));
            var handshake = await Handshake.RecordAsync(master);
            var peers = new Dictionary<string, LoadedPeer>();
            foreach (var kind in Kinds.Prepend("unchanged"))
            {
                peers[kind] = await LoadedPeer.ConnectAsync(master, handshake);
            }

            try
            {
                var root = peers["unchanged"].Root.ToArray();
                await peers["unchanged"].SendRequestAsync(1, RequestOf("upsert", root));
                Assert.NotNull(await peers["unchanged"].ReceiveReplyOrTheEndAsync(1));

                NestedRoot.Patch(root, place);
                foreach (var kind in Kinds)
                {
                    if (kind == "insert")
                    {
                        await nested.DeleteAsync("code");
                    }

                    var journaled = provider.Journal.Count;
                    var position = master.Position;

                    await peers[kind].SendRequestAsync(1, RequestOf(kind, root));

                    Assert.Null(await peers[kind].ReceiveReplyOrTheEndAsync(1));
                    Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
                    Assert.Equal(position, master.Position);
                    Assert.Equal(journaled, provider.Journal.Count);
                }
            }
            finally
            {
                foreach (var peer in peers.Values)
                {
                    peer.Dispose();
                }
            }

            Assert.False(nested.TryGet("code", out _, out _));
        }
        finally
        {
            await master.DisposeAsync();
        }

        await using var reopened = await OpenAsync(provider);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, reopened.State);
        Assert.False(reopened.Set("Nested").TryGet("code", out _, out _));
    }

    private static byte[] RequestOf(string kind, byte[] root)
    {
        var key = ForwardPayload.KeyOf("code");

        return kind switch
        {
            "replace" => ForwardPayload.Request(ForwardPayload.Replace, NestedRoot.TypeId, key, root),
            "upsert" => ForwardPayload.Request(ForwardPayload.Upsert, NestedRoot.TypeId, key, root),
            "batch member" => ForwardPayload.BatchRequest([(ForwardPayload.Upsert, NestedRoot.TypeId, key, root)]),
            _ => ForwardPayload.Request(ForwardPayload.Insert, NestedRoot.TypeId, key, root),
        };
    }

    private static async Task<EngineDatabase> OpenAsync(ControlledProvider provider)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = NestedRoot.Schema,
            OpenTimeout = Bound,
            ListenUri = LoopbackAddresses.NextListenUri(),
        }, new EngineTestInputs { DisableBackgroundMaintenance = true });

        await ListenFailure.ExplainAsync(master.OpenAsync().AsTask().WaitAsync(Bound));
        return master;
    }
}
