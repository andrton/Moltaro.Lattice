using System.Text.RegularExpressions;

namespace Moltaro.Lattice.Tests.Views.Membership;

// Each schema stores DisplayOrder in a different place, so each has its own classes, which mark
// [LatticeNotStored] exactly the property without a field, and its own generated views.
public sealed class TypedViewMembershipTests
{
    [Fact]
    public async Task A_view_generated_without_a_schema_file_can_read_inherited_fields_and_ignore_CLR_only_properties()
    {
        await using var database = await TestDatabases.OpenMasterAsync(Schema<MembershipItem, MembershipAddress>());
        var items = database.Set<MembershipItem>();
        var records = database.Set("Item");
        await items.InsertAsync(new MembershipItem { Id = 7, DisplayOrder = 4, Home = new MembershipAddress { Zip = 1234, DisplayOrder = 3 } });

        Assert.True(items.TryView(7, static (MembershipView view) => (view.Id, view.Home.Zip), out var byClass));
        Assert.True(records.TryView(7, static view => (view["Id"].Get<int>(), view["Home"].Owned["Zip"].Get<int>()), out var byName));
        Assert.Equal((7, 1234), byName);
        Assert.Equal(byName, byClass);
        Assert.Null(typeof(MembershipView).GetProperty(nameof(MembershipItem.DisplayOrder)));
        Assert.Null(typeof(MembershipView).GetProperty(nameof(MembershipItem.Home))!.PropertyType.GetProperty(nameof(MembershipAddress.DisplayOrder)));
    }

    [Fact]
    public async Task A_view_generated_without_a_schema_file_has_no_member_for_a_property_marked_LatticeNotStored_and_binds_without_a_mark_of_its_own()
    {
        await using var database = await TestDatabases.OpenMasterAsync(Schema<MarkedOrderItem, MembershipAddress>());
        var items = database.Set<MarkedOrderItem>();
        await items.InsertAsync(new MarkedOrderItem { Id = 7, DisplayOrder = 4, Home = new MembershipAddress { Zip = 1234, DisplayOrder = 3 } });

        Assert.True(items.TryView(7, static (MarkedOrderView view) => (view.Id, view.Home.Zip), out var read));
        Assert.Equal((7, 1234), read);
        Assert.Null(typeof(MarkedOrderView).GetProperty(nameof(MarkedOrderItem.DisplayOrder)));
        Assert.Null(typeof(MarkedOrderView).GetProperty(nameof(MarkedOrderItem.Home))!.PropertyType.GetProperty(nameof(MembershipAddress.DisplayOrder)));
    }

    [Theory]
    [InlineData("DisplayOrder")]
    [InlineData("Home.DisplayOrder")]
    public Task A_persisted_field_omitted_from_the_generated_view_is_refused_at_first_binding(string path) => path == "DisplayOrder"
        ? ExpectOmittedFieldRefusedAsync<RootOrderItem, RootOrderAddress, RootOrderView>(
            path,
            new RootOrderItem { Id = 7, DisplayOrder = 4, Home = new RootOrderAddress { Zip = 1234, DisplayOrder = 3 } },
            static copy => copy.DisplayOrder)
        : ExpectOmittedFieldRefusedAsync<HomeOrderItem, HomeOrderAddress, HomeOrderView>(
            path,
            new HomeOrderItem { Id = 7, DisplayOrder = 4, Home = new HomeOrderAddress { Zip = 1234, DisplayOrder = 3 } },
            static copy => copy.Home.DisplayOrder);

    [Theory]
    [InlineData("Home.DisplayOrder", "DisplayOrder")]
    [InlineData("DisplayOrder", "Home.DisplayOrder")]
    public Task A_generated_projection_without_a_matching_schema_field_is_refused_at_first_binding(string persisted, string missing) => persisted == "DisplayOrder"
        ? ExpectUnmatchedProjectionRefusedAsync<RootOrderItem, RootOrderAddress, UnfilteredRootOrderView>(
            persisted,
            missing,
            new RootOrderItem { Id = 7, DisplayOrder = 4, Home = new RootOrderAddress { Zip = 1234, DisplayOrder = 3 } })
        : ExpectUnmatchedProjectionRefusedAsync<HomeOrderItem, HomeOrderAddress, UnfilteredHomeOrderView>(
            persisted,
            missing,
            new HomeOrderItem { Id = 7, DisplayOrder = 4, Home = new HomeOrderAddress { Zip = 1234, DisplayOrder = 3 } });

    private static async Task ExpectOmittedFieldRefusedAsync<TItem, TAddress, TView>(string path, TItem item, Func<TItem, int> persistedOf)
        where TItem : MembershipKey
        where TView : ILatticeEntityView<TView, TItem>, allows ref struct
    {
        await using var database = await TestDatabases.OpenMasterAsync(Schema<TItem, TAddress>(path));
        var items = database.Set<TItem>();
        await items.InsertAsync(item);
        var copy = Assert.IsType<TItem>(items.Get(7));
        var expected = path == "DisplayOrder" ? 4 : 3;
        var persisted = persistedOf(copy);
        Assert.Equal(expected, persisted);

        var error = Assert.Throws<LatticeException>(() => items.TryView<int, TView, int>(7,
            static _ => throw new InvalidOperationException("A view with an omitted persisted field ran its viewer."), out _));
        AssertMissingField(path, error);
    }

    private static async Task ExpectUnmatchedProjectionRefusedAsync<TItem, TAddress, TView>(string persisted, string missing, TItem item)
        where TItem : MembershipKey
        where TView : ILatticeEntityView<TView, TItem>, allows ref struct
    {
        await using var database = await TestDatabases.OpenMasterAsync(Schema<TItem, TAddress>(persisted));
        var items = database.Set<TItem>();
        await items.InsertAsync(item);
        Assert.NotNull(items.Get(7));

        var error = Assert.Throws<LatticeException>(() => items.TryView<int, TView, int>(7,
            static _ => throw new InvalidOperationException("A view with a missing schema field ran its viewer."), out _));

        AssertMissingField(missing, error);
    }

    private static void AssertMissingField(string path, LatticeException error)
    {
        Assert.Equal(LatticeErrorEnum.BindingFailed, error.Error);
        Assert.Matches($@"(?<![\w.]){Regex.Escape(path)}(?![\w.])", error.Message);
    }

    private static LatticeSchema Schema<TItem, TAddress>(string? path = null)
    {
        const string displayOrder = """, { "Id": 3, "Name": "DisplayOrder", "Type": "Int32" }""";
        var rootFields = path == "DisplayOrder" ? displayOrder : "";
        var nestedFields = path == "Home.DisplayOrder" ? displayOrder : "";

        return LatticeSchema.Compile($$"""
            {
              "OwnedTypes": [
                {
                  "Id": 1, "Name": "Address", "ClrType": "{{typeof(TAddress).FullName}}",
                  "Fields": [ { "Id": 1, "Name": "Zip", "Type": "Int32" }{{nestedFields}} ]
                }
              ],
              "EntityTypes": [
                {
                  "Id": 1, "Name": "Item", "ClrType": "{{typeof(TItem).FullName}}",
                  "Fields": [
                    { "Id": 1, "Name": "Id", "Type": "Int32" },
                    { "Id": 2, "Name": "Home", "Type": "Owned", "OwnedType": "Address" }{{rootFields}}
                  ],
                  "PrimaryKey": [1]
                }
              ]
            }
            """);
    }
}
