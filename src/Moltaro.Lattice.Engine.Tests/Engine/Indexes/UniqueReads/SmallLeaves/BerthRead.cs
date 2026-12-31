using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.SmallLeaves.LeafSchema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.SmallLeaves;

// The reads of the berth that has a number, by the full key of ByNumber (LeafSchema): the default when none has it.
internal static class BerthRead
{
    public static readonly string[] Forms = ["Get", "TryGet with revision", "TryView", "Get by name", "TryView by name"];

    public static SlotOwner Of(ILatticeDatabase node, string form, long number)
    {
        var key = KeyOf(number);
        var byClass = node.Set<Berth>().Index(ByNumber);
        var byName = node.Set("Berth").Index(ByNumber);
        LatticeRevision? revision = null;
        (long Id, long Number, long Turn) found = default;

        switch (form)
        {
            case "Get":
                found = byClass.Get(key) is { } entity ? (entity.Id, entity.Number, entity.Turn) : default;
                break;

            case "TryGet with revision":
                found = byClass.TryGet(key, out entity, out var given) ? (entity.Id, entity.Number, entity.Turn) : default;
                revision = given;
                break;

            case "TryView":
                byClass.TryView(key, static (BerthView view) => (view.Id, view.Number, view.Turn), out found);
                break;

            case "Get by name":
                found = byName.Get(key) is { } record ? (record.Get<long>("Id"), record.Get<long>("Number"), record.Get<long>("Turn")) : default;
                break;

            case "TryView by name":
                byName.TryView(
                    key,
                    static (LatticeRecordView view) => (view["Id"].Get<long>(), view["Number"].Get<long>(), view["Turn"].Get<long>()),
                    out found);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(form), form, "No such form of the read.");
        }

        Assert.True(found.Id == 0 || found.Number == number, $"{form} of the number {number} found berth {found.Id}, which has {found.Number}.");

        var expected = found.Id == 0 ? default : SlotOwner.RevisionOf(found.Turn, node.Position);
        Assert.True(revision is null || revision == expected,
            $"{form} of the number {number} gave berth {found.Id} of turn {found.Turn} the revision {revision} and not {expected}.");

        return new SlotOwner(found.Id, found.Turn);
    }
}
