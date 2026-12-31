using System.Globalization;
using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads;

// The reads of the entity of Numbered (UniqueSchema) that has a number, by the full key of ByNumber: the owned read and the
// view, each through the class and by name.
internal static class OwnerRead
{
    public static readonly string[] Forms = ["Get", "Get by name", "TryView", "TryView by name"];

    // The id of the entity that has the number, or null when none has it.
    public static long? Of(ILatticeDatabase node, string form, long number)
    {
        var key = IndexKey.Equal(number);
        var byClass = node.Set<UniqueSchema.Numbered>().Index("ByNumber");
        var byName = node.Set("Numbered").Index("ByNumber");

        (long Id, long Number)? owner = form switch
        {
            "Get" => byClass.Get(key) is { } entity ? (entity.Id, entity.Number) : null,
            "Get by name" => byName.Get(key) is { } record ? (record.Get<long>("Id"), record.Get<long>("Number")) : null,
            "TryView" => byClass.TryView(key, static (NumberedView view) => (view.Id, view.Number), out var viewed) ? viewed : null,
            "TryView by name" => byName.TryView(key, static (LatticeRecordView view) => (view["Id"].Get<long>(), view["Number"].Get<long>()), out var viewed) ? viewed : null,
            _ => throw new ArgumentOutOfRangeException(nameof(form), form, "No such form of the read."),
        };

        Assert.True(owner is null || owner.Value.Number == number, $"The read of {number} found entity {owner?.Id}, whose number is {owner?.Number}.");

        return owner?.Id;
    }

    // The entity found, "absent", or how the read failed.
    public static string Told(Func<long?> read)
    {
        try
        {
            return read()?.ToString(CultureInfo.InvariantCulture) ?? "absent";
        }
        catch (LatticeException failure)
        {
            return failure.Error.ToString();
        }
        catch (Exception failure) when (failure is ArgumentException or ObjectDisposedException or InvalidTimeZoneException)
        {
            return failure.GetType().Name;
        }
    }
}
