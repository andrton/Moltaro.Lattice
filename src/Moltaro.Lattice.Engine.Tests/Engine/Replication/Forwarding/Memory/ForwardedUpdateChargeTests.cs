using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// The master charges a forwarded update for each command it decodes, before the request registers, so that its
// charge holds what the decoded commands hold. Two updates of "code" through one child, of one command and of two,
// differ in their charge when they register by at least the place of the second decoded command (UpdateCommand):
// a charge for the count of members alone, one in each, cannot tell them apart. Nor does the master take anything
// for the commands an update announces before it has decoded them: one that announces as many as its bytes allow
// and ends invalid at its first is refused with nothing allocated for the rest. The second test reads the bytes the
// whole process allocates, so the tests run alone.
[Collection<WholeProcessAllocationCollection>]
public sealed class ForwardedUpdateChargeTests
{
    private const byte Update = (byte)WriteKindEnum.Update;

    // The fewest bytes of an update command, its kind and its field: an update announces one command per five bytes
    // at most.
    private const int CommandBytes = 5;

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

    // The update fills one frame, so that the master holds all of it, charged, when it reads the count; the
    // connection ends, as for any request that is not valid.
    [Fact(Skip = ReviewFixes.NotImplemented)]
    public async Task A_forwarded_update_that_announces_the_most_commands_its_frame_allows_and_ends_invalid_early_is_refused_with_nothing_allocated_for_them()
    {
        var allocator = new CountingNativeAllocator();
        await using var master = await LoadedPeer.OpenMasterAsync(inputs: new EngineTestInputs { Allocator = allocator, DisableBackgroundMaintenance = true });
        using var peer = await LoadedPeer.ConnectAsync(master);
        var revision = LoadedPeer.RevisionOfCode(master);
        var (body, count) = InvalidUpdateFillingAFrame();
        var frames = peer.RequestFrames(1, body);
        Assert.Single(frames);

        var before = GC.GetTotalAllocatedBytes(precise: true);
        await peer.Peer.SendAsync(frames[0]);
        var reply = await peer.ReceiveReplyOrTheEndAsync(1);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        Assert.Null(reply);
        var array = (long)count * Unsafe.SizeOf<UpdateCommand>();
        Assert.True(allocated < array, $"An invalid update that announces {count} commands made the process allocate {allocated} bytes; their array takes {array}.");
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Equal(revision, LoadedPeer.RevisionOfCode(master));
        ExpectAtRest(master, allocator);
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

    // An update of "code" whose commands fill the rest of one frame of a request: it announces as many as their bytes
    // allow, and its first command names a numeric representation that is none.
    private static (byte[] Body, int Count) InvalidUpdateFillingAFrame()
    {
        var key = ForwardPayload.KeyOf("code");
        var request = ForwardPayload.Request(Update, MarkedRoot.TypeId, key, []).Length;
        var commands = new byte[Protocol.MaxDataPayload - sizeof(ulong) - ForwardPayload.HeadLength - request];
        var count = (commands.Length - sizeof(uint)) / CommandBytes;
        BinaryPrimitives.WriteUInt32LittleEndian(commands, (uint)count);
        commands[sizeof(uint)] = byte.MaxValue;

        return (ForwardPayload.Request(Update, MarkedRoot.TypeId, key, commands), count);
    }
}
