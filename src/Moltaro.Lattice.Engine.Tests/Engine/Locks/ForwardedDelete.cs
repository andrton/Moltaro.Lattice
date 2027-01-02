using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Tests.Engine.Locks;

// A decoded request at the point where the receiver would register it.
// Its own input budget makes release observable independently of publication.
internal sealed class ForwardedDelete
{
    private readonly MemoryBudget _inputs = new();
    private readonly DatabaseParts _parts;
    private readonly BatchMember[] _members;

    public ForwardedDelete(EngineDatabase master, long key = 1, bool batch = false, LatticeOperationId id = default)
    {
        _parts = master.Parts!;
        var table = Assert.Single(_parts.Tables.InSchemaOrder, table => table.EntityType.Name == "Piece");
        BatchMember Member(long value) =>
            new(WriteKindEnum.Delete, table, EntityKey.OfInteger(LatticeFieldTypeEnum.Int64, value), null, default);

        _members = batch ? [Member(key), Member(key + 1)] : [Member(key)];
        var coordinator = _parts.Coordinator;
        var schema = coordinator.SchemaFingerprint;
        var fingerprint = batch
            ? RequestEncoding.Fingerprint(schema, _members)
            : RequestEncoding.Fingerprint(schema, table, WriteKindEnum.Delete, _members[0].Key, null, null, null, null);
        if (!id.IsValid)
        {
            id = new LatticeOperationId(_parts.Clock.History, coordinator.Generation, Guid.NewGuid());
        }

        var estimate = batch ? BatchInputCharge.UnitBytes(_members.Length) : BatchInputCharge.WriteBytes(0);
        var deadline = new ForwardedDeadline(coordinator.OperationTime.GetTimestamp(), TimeSpan.FromHours(1));
        _inputs.Reserve(128);
        var replies = new RecordedReplies(_parts.Delivery, _inputs)
        {
            Reset = static () => Assert.Fail("The reply of a forwarded write was not recorded."),
        };
        Origin = new ForwardedOrigin(replies, 1, default, _inputs, 128, estimate, new OperationIdentity(id, fingerprint), deadline);
    }

    public ForwardedOrigin Origin { get; }

    public void Forward()
    {
        var member = _members[0];
        if (_members.Length == 1)
        {
            _parts.Coordinator.Forward(member.Table, member.Kind, member.Key, Origin, null);
            return;
        }

        var keys = new BatchEntities(_members.Length);
        foreach (var item in _members)
        {
            keys.Add((item.Table, item.Key));
        }

        _parts.Coordinator.Forward(_members, keys, Origin);
    }

    public async Task<RecordedReply> ReplyAsync()
    {
        await Eventually.HoldsAsync(() => Origin.Replies.HasReplies && _inputs.Charged == 0,
            "The forwarded write did not record its reply and release its input.");
        Assert.True(Origin.Replies.TryTake(out var reply));
        Assert.False(Origin.Replies.HasReplies);
        return reply;
    }
}
