using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

public sealed class DurableWriteTests
{
    [Theory(Skip = PersistenceSkip.Pending)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task Refusal_precedes_admission_execution_and_receipt_retention(bool forwarded, bool batch, bool retry)
    {
        var commits = new HeldPersistence(holding: false);
        var submittedId = default(LatticeOperationId);
        await using var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            PersistenceProvider = new ControlledProvider(),
            Schema = PieceSchema.Schema,
            ListenUri = MasterAndChild.Loopback,
            OperationSubmitting = id => submittedId = id,
        }, new EngineTestInputs { Persistence = commits });
        await master.OpenAsync();
        await using var child = await ReplicationNodes.OpenChildAsync(new LatticeDatabaseOptions
        {
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = master.ListenUri,
            OperationSubmitting = id => submittedId = id,
        }, new EngineTestInputs());
        var sender = forwarded ? child : master;
        var initial = master.Position;
        var id = new LatticeOperationId(initial.History, master.Parts!.Coordinator.Generation, Guid.NewGuid());
        var session = retry ? LatticeSession.ForRetry(id) : new LatticeSession();
        var records = sender.Set("Piece");
        var piece = PieceSchema.RecordOf(records.EntityType, 1, 10);
        using var writes = sender.CreateWriteBatch();
        if (batch)
        {
            writes.Insert(piece);
            writes.Insert(PieceSchema.RecordOf(records.EntityType, 2, 10));
        }

        var submitted = batch ? writes.CommitAsync(session) : records.InsertAsync(piece, session);
        var result = submitted.AsTask().WaitAsync(Bound);
        if (forwarded)
        {
            var refusal = await Assert.ThrowsAsync<LatticeException>(() => result);
            Assert.Equal(LatticeErrorEnum.Unavailable, refusal.Error);
            Assert.Contains("Durable", refusal.Message, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            await Assert.ThrowsAsync<NotSupportedException>(() => result);
        }

        Assert.Empty(commits.Commits);
        var operation = retry ? id : submittedId;
        if (operation.IsValid)
        {
            Assert.Equal(LatticeOperationStateEnum.Unknown, (await master.GetOperationStatusAsync(operation)).State);
        }
        Assert.Equal(initial, master.Position);
        Assert.Equal(initial, child.Position);
        Assert.Empty(master.Set("Piece").Enumerate());
    }
}
