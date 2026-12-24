using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Versions;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.FailoverNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.Breaker;

// Probes against "the members of a batch keep their order, their places and a state each, whatever the random half of the
// leadership" (docs/design/write-path.md, "What the executor does"), for halves that meet the number of a member or its
// highest bits.
public sealed class MemberMarkProbes
{
    public static TheoryData<uint> Halves => [0, 1, 3, 6, 7, 0x8000_0000, 0xFFFF_0000, uint.MaxValue];

    // The members 1 and 4 change nothing, so the places of the others are not those of the changes.
    [Theory]
    [MemberData(nameof(Halves))]
    public async Task Each_member_has_a_state_of_its_own_that_every_node_and_every_later_master_gives_alike(uint half)
    {
        var store = new ControlledProvider();
        LatticeRecord[] members;
        KeptState[] states;
        await using (var master = await OpenMasterAsync(store, half, VersionedTypes.Schema))
        {
            await using var following = await OpenChildAsync(master);
            await InsertAsync(master, VersionedTypes.Stamped, 9);
            await InsertAsync(master, VersionedTypes.Numbered, 9);
            var before = new[] { VersionedTypes.Read(master, VersionedTypes.Stamped, 9), VersionedTypes.Read(master, VersionedTypes.Numbered, 9) };
            members =
            [
                VersionedTypes.Of(master, VersionedTypes.Numbered, 1, "first"),
                VersionedTypes.Of(master, VersionedTypes.Stamped, 1, "second"),
                VersionedTypes.Of(master, VersionedTypes.Numbered, 9, "third"),
                VersionedTypes.Of(master, VersionedTypes.Stamped, 9, "fourth"),
            ];
            using var batch = master.CreateWriteBatch();
            batch.Delete(VersionedTypes.Numbered, 100L);
            batch.Upsert(members[0]);
            batch.Upsert(members[1]);
            batch.Delete(VersionedTypes.Stamped, 100L);
            batch.Upsert(members[2]);
            batch.Upsert(members[3]);
            var committed = await batch.CommitAsync();
            states = Read(master, members);

            Assert.Equal(members.Select(member => member["Version"]), states.Select(state => state.Version));
            Assert.Equal(states.Length + before.Length, states.Concat(before).Select(state => state.Revision).Distinct().Count());
            Assert.Equal(states.Length + before.Length, states.Concat(before).Select(state => state.Version).Distinct().Count());
            Assert.DoesNotContain(states, state => state.Version is 0L);

            await following.WaitForPositionAsync(committed.Position);
            await using var loaded = await OpenChildAsync(master);
            Assert.Equal(states, Read(following, members));
            Assert.Equal(states, Read(loaded, members));
        }

        await using (var fromTheJournal = await OpenMasterAsync(store, half, VersionedTypes.Schema))
        {
            Assert.Equal(states, Read(fromTheJournal, members));
            await fromTheJournal.CheckpointAsync();
        }

        Assert.Equal(store.Head.Sequence, store.Head.BaseSequence);
        await using var fromTheBase = await OpenMasterAsync(store, half, VersionedTypes.Schema);
        Assert.Equal(states, Read(fromTheBase, members));
        foreach (var member in members)
        {
            await fromTheBase.Set(member.EntityType.Name).ReplaceAsync(member);
        }
    }

    // Through a child and on the master, the refusal and its repeat on the next master name the same member.
    [Theory]
    [MemberData(nameof(Halves))]
    public async Task A_refusal_names_the_place_of_its_member(uint half)
    {
        var store = new ControlledProvider();
        var refusals = new List<(LatticeOperationId Id, LatticeErrorEnum Error, int Place)>();
        await using (var master = await OpenMasterAsync(store, half, VersionedTypes.Schema))
        {
            await using var child = await OpenChildAsync(master);
            await InsertAsync(master, VersionedTypes.Numbered, 9);
            await child.WaitForPositionAsync(master.Position);
            foreach (var node in new[] { master, child })
            {
                for (var place = 0; place < 5; place++)
                {
                    foreach (var error in new[] { LatticeErrorEnum.RevisionConflict, LatticeErrorEnum.DuplicateKey, LatticeErrorEnum.NotFound })
                    {
                        using var batch = node.CreateWriteBatch();
                        for (var before = 0; before < place; before++)
                        {
                            AddAccepted(batch, node, before);
                        }

                        AddRefused(batch, node, error);
                        AddAccepted(batch, node, place);
                        var refused = await Assert.ThrowsAsync<LatticeException>(() => batch.CommitAsync().AsTask());

                        Assert.Equal((error, place), (refused.Error, refused.OperationIndex));
                        refusals.Add((refused.OperationId!.Value, error, place));
                    }
                }
            }
        }

        await using var next = await OpenMasterAsync(store, half, VersionedTypes.Schema);
        foreach (var (id, error, place) in refusals)
        {
            var status = await next.GetOperationStatusAsync(id);
            Assert.Equal((error, place), (status.Error, status.OperationIndex));
        }
    }

    // A delete that changes nothing at the first place, inserts at the others.
    private static void AddAccepted(ILatticeWriteBatch batch, EngineDatabase node, int place)
    {
        if (place == 0)
        {
            batch.Delete(VersionedTypes.Numbered, 100L);
            return;
        }

        batch.Insert(VersionedTypes.Of(node, VersionedTypes.Numbered, 10 + place, "accepted"));
    }

    private static void AddRefused(ILatticeWriteBatch batch, EngineDatabase node, LatticeErrorEnum error)
    {
        switch (error)
        {
            case LatticeErrorEnum.RevisionConflict:
                // No state has the version 1.
                var stale = VersionedTypes.Of(node, VersionedTypes.Numbered, 9, "refused");
                stale["Version"] = 1L;
                batch.Replace(stale);
                break;
            case LatticeErrorEnum.DuplicateKey:
                batch.Insert(VersionedTypes.Of(node, VersionedTypes.Numbered, 9, "refused"));
                break;
            default:
                var update = node.Set(VersionedTypes.Numbered).CreateUpdate(50L);
                update.Assign("Name", "refused");
                batch.Update(update);
                break;
        }
    }

    private static async Task InsertAsync(EngineDatabase master, string type, long id) =>
        await master.Set(type).InsertAsync(VersionedTypes.Of(master, type, id, "before"));

    private static KeptState[] Read(EngineDatabase node, LatticeRecord[] entities) =>
        [.. entities.Select(entity => VersionedTypes.Read(node, entity.EntityType.Name, (long)entity["Id"]!))];
}
