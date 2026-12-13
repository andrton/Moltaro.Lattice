using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Tests.Engine.Diagnostics;

internal static class StatusChecks
{
    internal const string Pending = "Local status and failure containment are not implemented yet.";

    internal static void Inactive(ILatticeDatabase database, LatticeRoleEnum role, LatticeDatabaseStateEnum state,
        LatticeMaintenanceFailureEnum failure = LatticeMaintenanceFailureEnum.None)
    {
        var status = database.GetLocalStatus();
        Assert.Equal(role, status.Role);
        Assert.Equal(state, status.State);
        Assert.Equal(role == LatticeRoleEnum.Child ? LatticeConnectionStateEnum.Inactive : LatticeConnectionStateEnum.NotApplicable,
            status.Connection);
        Assert.Equal(LatticeStatusReasonEnum.None, status.Reason);
        Assert.Equal(failure, status.MaintenanceFailure);
        Assert.Null(status.MemoryLimitBytes);
        Assert.Null(status.MemoryUsedBytes);
        NoProgress(status);
    }

    internal static void NoProgress(LatticeDatabaseStatus status)
    {
        Assert.Null(status.Position);
        Assert.Null(status.PendingDeliveryBytes);
        Assert.Null(status.QueuedWrites);
    }

    internal static void Budget(MemoryBudget budget, LatticeDatabaseStatus status)
    {
        Assert.True(budget.Limit > 0);
        Assert.Equal(budget.Limit, status.MemoryLimitBytes);
        Assert.Equal(budget.Charged, status.MemoryUsedBytes);
    }

    internal static void Allocation(ILatticeDatabase database, int queued)
    {
        const int calls = 1024;
        for (var index = 0; index < calls; index++)
        {
            _ = database.GetLocalStatus();
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        var total = 0;
        for (var index = 0; index < calls; index++)
        {
            total += database.GetLocalStatus().QueuedWrites ?? -1;
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(queued * calls, total);
        Assert.InRange(allocated, 0, calls * 256L);
    }
}
