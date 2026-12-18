using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// The master charges a forwarded update for each command it decodes, before the request registers, so that its
// charge holds what the decoded commands hold. Two updates of "code" through one child, of one command and of two,
// differ in their charge when they register by at least the place of the second decoded command (UpdateCommand):
// a charge for the count of members alone, one in each, cannot tell them apart.
public sealed class ForwardedUpdateChargeTests
{
    private EngineDatabase? _master;

    private long _atRegistration;

    [Fact(Skip = ReviewFixes.NotImplemented)]
    public async Task A_forwarded_update_is_charged_for_each_command_it_decodes_before_it_registers()
    {
        var allocator = new CountingNativeAllocator();
        await using var master = await LoadedPeer.OpenMasterAsync(inputs: new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            BeforeForwardedRegistration = _ => Volatile.Write(ref _atRegistration, _master!.Budget.Charged),
        });
        _master = master;
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        var marked = child.Set("Marked");

        var one = await ChargeAtRegistrationAsync(allocator, marked, update => update.Assign("Marker", 1L));
        var two = await ChargeAtRegistrationAsync(allocator, marked, update =>
        {
            update.Assign("Marker", 2L);
            update.Assign("Name", "n");
        });

        Assert.True(two - one >= Unsafe.SizeOf<UpdateCommand>(),
            $"An update of two commands held {two} bytes of the charge when it registered, one of a single command {one}.");
    }

    // Updates "code" with the commands given through the child, and returns by how much the charge of the master,
    // at rest before, had grown when the update registered.
    private async Task<long> ChargeAtRegistrationAsync(CountingNativeAllocator allocator, ILatticeSet marked, Action<LatticeUpdate> commands)
    {
        ExpectAtRest(_master!, allocator);
        var charged = _master!.Budget.Charged;
        var update = marked.CreateUpdate("code");
        commands(update);

        var written = await update.CommitAsync().AsTask().WaitAsync(Bound);

        Assert.True(written.Changed);
        ExpectAtRest(_master, allocator);
        return Volatile.Read(ref _atRegistration) - charged;
    }
}
