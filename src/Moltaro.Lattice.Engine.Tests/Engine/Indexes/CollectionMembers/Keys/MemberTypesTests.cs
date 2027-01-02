using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Keys;

// The tests over every type a member can have run over the types of Shelf. A type an index can hold that is not among them
// would have no test.
public sealed class MemberTypesTests
{
    [Fact]
    public void Member_types_are_those_with_an_equality()
    {
        var declared = Enum.GetValues<LatticeFieldTypeEnum>().Where(FieldTypes.HasEquality).ToHashSet();
        var covered = new HashSet<LatticeFieldTypeEnum>();

        foreach (var member in ShelfSchema.MemberTypes)
        {
            var schema = ShelfAccess.Of(member.Name).Compile("Utf8");
            Assert.True(schema.TryGetEntityType("Shelf", out var shelf));
            covered.Add(shelf.Fields.Single(field => field.Name == "Elements").Declaration.Element!.Type);
        }

        Assert.True(declared.SetEquals(covered), $"No member has the type {string.Join(", ", declared.Except(covered))}.");
    }
}
