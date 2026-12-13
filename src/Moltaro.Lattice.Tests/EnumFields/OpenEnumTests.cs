namespace Moltaro.Lattice.Tests.EnumFields;

public sealed class OpenEnumTests
{
    private static string Descriptor(bool open) => $$"""
        {
          "Enums": [
            {
              "Id": 1, "Name": "Stage", "UnderlyingType": "Int8", "Open": {{(open ? "true" : "false")}},
              "Members": [
                { "Name": "Active", "Value": 1, "Canonical": true },
                { "Name": "Enabled", "Value": 1 }
              ]
            },
            {
              "Id": 2, "Name": "Mask", "UnderlyingType": "UInt64", "Flags": true, "Open": {{(open ? "true" : "false")}},
              "Members": [
                { "Name": "Read", "Value": 1 }, { "Name": "Write", "Value": 2 }, { "Name": "Both", "Value": 3 }
              ]
            }
          ],
          "EntityTypes": [
            {
              "Id": 1, "Name": "Permission", "ClrType": "{{typeof(Permission).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int32" },
                { "Id": 2, "Name": "Stage", "Type": "Enum", "Enum": "Stage" },
                { "Id": 3, "Name": "Mask", "Type": "Enum", "Enum": "Mask" }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByStage", "Fields": [2] }, { "Id": 2, "Name": "ByMask", "Fields": [3] } ]
            }
          ]
        }
        """;

    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData(true)]
    [InlineData(false)]
    public void The_saved_definition_distinguishes_named_values_allowed_codes_and_codes_outside_the_backing_type(bool open)
    {
        var schema = LatticeSchema.Compile(Descriptor(open));
        using var stream = new MemoryStream();
        schema.Save(stream);
        stream.Position = 0;
        var restored = LatticeSchema.Load(stream);
        Assert.Equal(schema.Fingerprint, restored.Fingerprint);

        foreach (var form in new[] { schema, restored })
        {
            var stage = form.EnumTypes[0];
            var mask = form.EnumTypes[1];
            Assert.Equal(open, stage.IsOpen);
            Assert.Equal(open, mask.IsOpen);
            Assert.False(stage.IsFlags);
            Assert.True(mask.IsFlags);
            Assert.Equal(["Active", "Enabled"], stage.Members.Select(member => member.Name));
            Assert.True(stage.Members[0].IsCanonical);
            Assert.False(stage.Members[1].IsCanonical);
            Assert.True(stage.IsValid(1));
            Assert.Equal(open, stage.IsValid(0));
            Assert.Equal(open, stage.IsValid(-128));
            Assert.False(stage.IsValid(-129));
            Assert.False(stage.IsValid(128));
            Assert.True(mask.IsValid(0));
            Assert.True(mask.IsValid(3));
            Assert.Equal(open, mask.IsValid(5));
            Assert.Equal(open, mask.IsValid(ulong.MaxValue));
            Assert.False(mask.IsValid((Int128)ulong.MaxValue + 1));
            Assert.False(mask.IsValid(-1));
        }

        var implicitClosed = LatticeSchema.Compile(Descriptor(false).Replace(", \"Open\": false", ""));
        Assert.All(implicitClosed.EnumTypes, type => Assert.False(type.IsOpen));
        Assert.Equal(LatticeSchema.Compile(Descriptor(false)).Fingerprint, implicitClosed.Fingerprint);
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public async Task Unknown_signed_codes_and_unsigned_flags_keep_their_values_and_numeric_order_on_both_nodes()
    {
        await using var master = await TestData.OpenMasterAsync(MasterAndChild.Loopback, LatticeSchema.Compile(Descriptor(true)));
        var typed = master.Set<Permission>();
        await typed.InsertAsync(new Permission { Id = 1, Stage = (StageEnum)sbyte.MinValue, Mask = (AccessMaskEnum)ulong.MaxValue });
        await typed.InsertAsync(new Permission { Id = 2, Stage = StageEnum.Enabled, Mask = AccessMaskEnum.Both });

        await using var child = await TestData.OpenChildAsync(master.ListenUri!);
        Assert.Equal(master.Schema.Fingerprint, child.Schema.Fingerprint);
        Assert.All(child.Schema.EnumTypes, type => Assert.True(type.IsOpen));
        var records = child.Set("Permission");
        Assert.Equal(ulong.MaxValue, records.Get(1)!["Mask"]);
        await records.InsertAsync(new LatticeRecord(records.EntityType) { ["Id"] = 3, ["Stage"] = 0, ["Mask"] = 0 });
        var session = new LatticeSession();
        await typed.InsertAsync(new Permission { Id = 4, Stage = (StageEnum)127, Mask = (AccessMaskEnum)(1UL << 63) }, session);
        Assert.Equal((sbyte)127, (await records.GetAsync(4, session)).Entity!["Stage"]);

        foreach (var node in new[] { master, child })
        {
            var permissions = node.Set<Permission>();
            var byName = node.Set("Permission");
            Assert.Equal((StageEnum)sbyte.MinValue, permissions.Get(1)!.Stage);
            Assert.Equal((AccessMaskEnum)ulong.MaxValue, permissions.Get(1)!.Mask);
            Assert.Equal((StageEnum)0, permissions.Get(3)!.Stage);
            Assert.Equal((sbyte)1, byName.Get(2)!["Stage"]);
            Assert.Equal(1UL << 63, byName.Get(4)!["Mask"]);
            var stages = permissions.Index("ByStage");
            var masks = byName.Index("ByMask");
            Assert.Equal([1, 3, 2, 4], stages.Find(IndexKey.All).Select(item => item.Id));
            Assert.Equal([3, 2, 4, 1], masks.Find(IndexKey.All).Select(item => item.Get<int>("Id")));
            Assert.Equal(1, Assert.Single(stages.Find(IndexKey.Equal(-128))).Id);
            Assert.Equal(4, Assert.Single(masks.Find(IndexKey.Equal(1UL << 63)))["Id"]);
            Assert.Throws<ArgumentException>(() => stages.Find(IndexKey.Equal(StageEnum.Active)));
            Assert.Throws<ArgumentException>(() => stages.Find(IndexKey.Equal(128)));
            Assert.Throws<ArgumentException>(() => masks.Find(IndexKey.Equal(-1)));
        }

        var edit = records.CreateUpdate(2);
        edit.Assign("Mask", 5UL);
        edit.Assign("Stage", -5);
        await edit.CommitAsync();
        Assert.Equal((StageEnum)(-5), typed.Get(2)!.Stage);
        Assert.Equal(5UL, records.Get(2)!["Mask"]);
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public async Task A_closed_type_rejects_unknown_codes_and_bits_on_write_and_search()
    {
        await using var database = await TestData.OpenMasterAsync(schema: LatticeSchema.Compile(Descriptor(false)));
        var typed = database.Set<Permission>();
        var records = database.Set("Permission");
        await TestData.ExpectErrorAsync(LatticeErrorEnum.ValidationFailed,
            () => typed.InsertAsync(new Permission { Stage = (StageEnum)0 }));
        var record = new LatticeRecord(records.EntityType) { ["Id"] = 1, ["Stage"] = 1, ["Mask"] = 5 };
        await TestData.ExpectErrorAsync(LatticeErrorEnum.ValidationFailed, () => records.InsertAsync(record));
        Assert.Throws<ArgumentException>(() => typed.Index("ByStage").Find(IndexKey.Equal(0)));
        Assert.Throws<ArgumentException>(() => records.Index("ByMask").Find(IndexKey.Equal(5)));
        Assert.Empty(records.Enumerate());
    }

    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData("Int8", "UInt8")]
    [InlineData("Int8", "Int16")]
    [InlineData("Enabled", "Started")]
    [InlineData(", { \"Name\": \"Both\", \"Value\": 3 }", "")]
    [InlineData("\"Enabled\", \"Value\": 1", "\"Enabled\", \"Value\": 1 }, { \"Name\": \"Other\", \"Value\": 4")]
    [InlineData("\"Flags\": true", "\"Flags\": false")]
    public async Task Open_codes_still_require_the_exact_CLR_enum(string before, string after)
    {
        var descriptor = Descriptor(true).Replace(before, after);
        await using var database = await TestData.OpenMasterAsync(schema: LatticeSchema.Compile(descriptor));
        TestData.ExpectError(LatticeErrorEnum.BindingFailed, () => database.Set<Permission>());
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public void Even_an_open_type_requires_at_least_one_named_member()
    {
        TestData.ExpectError(LatticeErrorEnum.InvalidSchema, () => LatticeSchema.Compile("""
            {
              "Enums": [ { "Id": 1, "Name": "Level", "Open": true, "Members": [] } ],
              "EntityTypes": [
                { "Id": 1, "Name": "Item", "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int32" } ], "PrimaryKey": [1] }
              ]
            }
            """));
    }

    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData("\"Open\": true", "\"Open\": 1")]
    [InlineData("\"Open\": true", "\"Open\": null")]
    [InlineData("\"Enabled\"", "\"Active\"")]
    [InlineData("\"Canonical\": true", "\"Canonical\": false")]
    [InlineData("\"Value\": 3", "\"Value\": 5")]
    [InlineData("\"Value\": 1", "\"Value\": 128")]
    public void An_open_type_checks_its_descriptor_and_each_declared_member(string before, string after)
    {
        var descriptor = Descriptor(true);
        LatticeSchema.Compile(descriptor);
        TestData.ExpectError(LatticeErrorEnum.InvalidSchema, () => LatticeSchema.Compile(descriptor.Replace(before, after)));
    }
}
