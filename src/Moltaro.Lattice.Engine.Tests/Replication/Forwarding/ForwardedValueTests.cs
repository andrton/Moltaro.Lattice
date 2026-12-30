using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Replication.Forwarding;

// The master checks the values of the fixed-width fields of a forwarded root as it checks the operands of a
// forwarded partial update: a value its type refuses makes the request not valid, so the connection ends with no
// reply and nothing is executed. Were it accepted, an ordered index would compare it at publication and fault the
// master, and the journal of a durable master would hold an effect that no recovery can apply. The master is
// durable; a child made by hand (LoadedPeer) sends each kind of request with the value over the root of "code".
public sealed class ForwardedValueTests
{
    private static readonly string[] Kinds = ["replace", "upsert", "batch member", "insert"];

    public static IEnumerable<TheoryDataRow<string, string, bool>> Values =>
        from value in ValuedRoot.InvalidValues()
        from indexed in new[] { true, false }
        select new TheoryDataRow<string, string, bool>(value.Type, value.Value, indexed);

    [Theory]
    [MemberData(nameof(Values))]
    public async Task A_forwarded_root_with_a_value_its_type_refuses_is_not_valid_and_a_durable_master_stays_Ready_and_reopens_Ready(
        string type, string value, bool indexed)
    {
        var provider = new ControlledProvider();
        var master = await OpenAsync(provider);
        try
        {
            var valued = master.Set("Valued");
            await valued.InsertAsync(ValuedRoot.Record(valued.EntityType, "code"));
            var handshake = await Handshake.RecordAsync(master);
            var peers = new Dictionary<string, LoadedPeer>();
            foreach (var kind in Kinds)
            {
                peers[kind] = await LoadedPeer.ConnectAsync(master, handshake);
            }

            try
            {
                var root = peers[Kinds[0]].Root.ToArray();
                var bytes = ValuedRoot.InvalidValues().Single(invalid => invalid.Type == type && invalid.Value == value).Bytes;
                ValuedRoot.Overwrite(root, (indexed ? "Indexed" : "Plain") + type, bytes);

                foreach (var kind in Kinds)
                {
                    if (kind == "insert")
                    {
                        await valued.DeleteAsync("code");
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

            Assert.False(valued.TryGet("code", out _, out _));
        }
        finally
        {
            await master.DisposeAsync();
        }

        await using var reopened = await OpenAsync(provider);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, reopened.State);
        Assert.False(reopened.Set("Valued").TryGet("code", out _, out _));
    }

    // The types of ValuedRoot are every type of a field but those of variable width or made of values of other types,
    // a Reference holding the key of the entity type it refers to, and those whose every stored value is valid; each
    // has a value it refuses. A new fixed-width type fails here until it has its case.
    [Fact]
    public void Every_fixed_width_type_whose_stored_bytes_can_hold_a_value_it_refuses_has_a_case()
    {
        LatticeFieldTypeEnum[] composed =
        [
            LatticeFieldTypeEnum.String, LatticeFieldTypeEnum.Binary, LatticeFieldTypeEnum.Owned, LatticeFieldTypeEnum.List,
            LatticeFieldTypeEnum.Map, LatticeFieldTypeEnum.Set, LatticeFieldTypeEnum.Reference,
        ];
        LatticeFieldTypeEnum[] everyValueValid =
        [
            LatticeFieldTypeEnum.Int8, LatticeFieldTypeEnum.UInt8, LatticeFieldTypeEnum.Int16, LatticeFieldTypeEnum.UInt16,
            LatticeFieldTypeEnum.Int32, LatticeFieldTypeEnum.UInt32, LatticeFieldTypeEnum.Int64, LatticeFieldTypeEnum.UInt64,
            LatticeFieldTypeEnum.Float32, LatticeFieldTypeEnum.Float64, LatticeFieldTypeEnum.Guid, LatticeFieldTypeEnum.TimeSpan,
        ];
        var refusing = Enum.GetValues<LatticeFieldTypeEnum>().Except(composed).Except(everyValueValid).Select(type => type.ToString());

        Assert.Equal(refusing.Order(), ValuedRoot.Types.Order());
        Assert.Equal(ValuedRoot.Types.Order(), ValuedRoot.InvalidValues().Select(invalid => invalid.Type).Distinct().Order());
    }

    private static byte[] RequestOf(string kind, byte[] root)
    {
        var key = ForwardPayload.KeyOf("code");

        return kind switch
        {
            "replace" => ForwardPayload.Request(ForwardPayload.Replace, ValuedRoot.TypeId, key, root),
            "upsert" => ForwardPayload.Request(ForwardPayload.Upsert, ValuedRoot.TypeId, key, root),
            "batch member" => ForwardPayload.BatchRequest([(ForwardPayload.Upsert, ValuedRoot.TypeId, key, root)]),
            _ => ForwardPayload.Request(ForwardPayload.Insert, ValuedRoot.TypeId, key, root),
        };
    }

    private static async Task<EngineDatabase> OpenAsync(ControlledProvider provider)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = ValuedRoot.Schema,
            OpenTimeout = Bound,
            ListenUri = LoopbackAddresses.NextListenUri(),
        }, new EngineTestInputs { DisableBackgroundMaintenance = true });

        await ListenFailure.ExplainAsync(master.OpenAsync().AsTask().WaitAsync(Bound));
        return master;
    }
}
