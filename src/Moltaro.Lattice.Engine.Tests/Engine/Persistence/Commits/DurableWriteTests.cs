using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Commits;

public sealed class DurableWriteTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task Local_and_forwarded_writes_commit_once_and_retain_the_whole_result(bool forwarded, bool batch, bool retry)
    {
        var provider = new ControlledProvider();
        var submittedId = default(LatticeOperationId);
        await using var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = PieceSchema.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
            OperationSubmitting = id => submittedId = id,
        }, new EngineTestInputs());
        await master.OpenAsync();
        await using var child = await ReplicationNodes.OpenChildAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = master.ListenUri,
            OperationSubmitting = id => submittedId = id,
        }, new EngineTestInputs());
        var sender = forwarded ? child : master;
        var initial = master.Position;
        var id = new LatticeOperationId(initial.History, master.Parts!.Coordinator.Generation, Guid.NewGuid());
        var records = sender.Set("Piece");
        var piece = PieceSchema.RecordOf(records.EntityType, 1, 10);
        using var writes = sender.CreateWriteBatch();
        if (batch)
        {
            writes.Insert(piece);
            writes.Insert(PieceSchema.RecordOf(records.EntityType, 2, 10));
        }

        ValueTask<LatticeWriteResult> submitted;
        if (batch)
        {
            submitted = retry ? writes.CommitAsync(id) : writes.CommitAsync();
        }
        else
        {
            submitted = retry ? records.InsertAsync(piece, id) : records.InsertAsync(piece);
        }

        var result = await submitted.AsTask().WaitAsync(Bound);
        var operation = retry ? id : submittedId;
        Assert.True(operation.IsValid);
        Assert.Equal(operation, result.OperationId);
        Assert.True(result.Changed);
        Assert.Equal(new LatticePosition(initial.History, result.Position.Leadership, 1), result.Position);
        Assert.Equal(result.Position, master.Position);
        Assert.Equal(result.Position, sender.Position);
        Assert.Equal(batch ? 2 : 1, records.Enumerate().Count());
        Assert.Equal(operation, Assert.Single(provider.Journal).OperationId);
        Assert.Equal(result, (await sender.GetOperationStatusAsync(operation)).Result);

        await child.CloseAsync();
        await master.CloseAsync();
        await using var reopened = await DurableMaster.OpenAsync(provider);
        Assert.Equal(result.Position, reopened.Position);
        Assert.Equal(batch ? 2 : 1, reopened.Set("Piece").Enumerate().Count());
        Assert.Equal(result, (await reopened.GetOperationStatusAsync(operation)).Result);
    }
}
