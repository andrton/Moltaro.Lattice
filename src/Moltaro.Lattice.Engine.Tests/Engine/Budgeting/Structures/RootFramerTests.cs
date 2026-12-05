using System.Net.Sockets;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Structures;

// The framer of a load holds the payload of one frame outside the arena, a buffer of a load in transfer
// (docs/design/storage-and-maintenance.md, "The memory budget"): it is charged by the bytes of its array and
// reported while the framer is alive, and its disposal releases both.
public sealed class RootFramerTests
{
    [Fact]
    public void While_a_framer_is_alive_its_payload_is_charged_and_reported_and_its_disposal_releases_both()
    {
        var budget = new MemoryBudget();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connection = new FrameConnection(socket, new MemoryBudget());
        try
        {
            var framer = new RootFramer(connection, budget);
            var held = new List<HeldArray>();
            framer.ReportHeld(held);

            Assert.Equal([new HeldArray("RootFramer", typeof(byte), Protocol.MaxDataPayload)], held);
            Assert.Equal(MemoryBudget.ArrayBytes<byte>(Protocol.MaxDataPayload), budget.Charged);
            Assert.Equal(held.Sum(ArrayBytes), budget.Charged);

            framer.Dispose();
            var released = new List<HeldArray>();
            framer.ReportHeld(released);

            Assert.Empty(released);
            Assert.Equal(0, budget.Charged);
        }
        finally
        {
            connection.ReleaseBacking();
        }
    }

    [Fact]
    public void A_framer_whose_payload_the_budget_cannot_hold_is_refused_and_charges_nothing()
    {
        var budget = new MemoryBudget(MemoryBudget.ArrayBytes<byte>(Protocol.MaxDataPayload) - 8);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connection = new FrameConnection(socket, new MemoryBudget());
        try
        {
            Assert.Throws<BudgetRefusedException>(() => new RootFramer(connection, budget));
            Assert.Equal(0, budget.Charged);
        }
        finally
        {
            connection.ReleaseBacking();
        }
    }
}
