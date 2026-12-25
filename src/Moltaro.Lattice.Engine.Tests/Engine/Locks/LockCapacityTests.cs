using System.Reflection;
using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Engine.Locks;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Operations.OperationMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Locks;

public sealed class LockCapacityTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_remaining_reader_does_not_keep_the_tables_and_queues_of_a_whole_burst(bool distinct)
    {
        const int Count = 4_096;
        await using var master = await OpenAsync(new ControlledTime());
        var peer = new LockPeer(master.Position.History);
        var client = new ChildLockConnection(peer.Options, peer.Clock, peer.Time, () => { }, () => { }, new MemoryBudget());
        var connection = LockPeer.Connect(master);
        var replies = new LockReplies(master.Parts!.Delivery, master.Budget);
        var acquiring = new Task<ILatticeLockHandle?>[Count];
        for (var index = 0; index < Count; index++)
        {
            var name = distinct ? $"department:{index}" : "team";
            acquiring[index] = client.AcquireAsync(name, LatticeLockModeEnum.Shared, Bound, CancellationToken.None).AsTask();
        }

        await ExchangeAsync();
        var readers = await Task.WhenAll(acquiring).WaitAsync(Bound);
        var remaining = Assert.IsAssignableFrom<ILatticeLockHandle>(readers[0]);
        var releasing = readers.Skip(1).Select(reader => reader!.DisposeAsync().AsTask()).ToArray();
        await ExchangeAsync();
        await Task.WhenAll(releasing).WaitAsync(Bound);
        Assert.Null(await master.Locks.TryAcquireExclusiveAsync(remaining.Name));

        // Inspect physical capacity independently of the memory charge. The
        // live grant prevents idle-only cleanup from concealing retained arrays.
        var segments = (LockSegment[])master.Locks.GetType().GetField("_segments", Private)!.GetValue(master.Locks)!;
        var owners = new List<object> { client, connection, replies };
        foreach (var segment in segments)
        {
            owners.Add(segment);
            owners.AddRange(segment.Names.Values);
        }

        Assert.All(owners, owner =>
        {
            foreach (var field in owner.GetType().GetFields(Private))
            {
                var capacity = field.FieldType.GetMethod("EnsureCapacity", [typeof(int)]);
                if (capacity is not null && field.GetValue(owner) is { } collection)
                {
                    var slots = (int)capacity.Invoke(collection, [0])!;
                    Assert.True(slots <= Count / 64, $"{owner.GetType().Name}.{field.Name} retained {slots} slots.");
                }
            }
        });

        var last = remaining.DisposeAsync().AsTask();
        await ExchangeAsync();
        await last.WaitAsync(Bound);

        async Task ExchangeAsync()
        {
            while (client.TryDequeue(out var request))
            {
                var answer = connection.AcceptAsync(request, out var credited);
                await replies.RecordAsync(answer, credited).WaitAsync(Bound);
            }

            while (replies.TryTake(out var reply))
            {
                client.Receive(reply);
            }
        }
    }

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
}
