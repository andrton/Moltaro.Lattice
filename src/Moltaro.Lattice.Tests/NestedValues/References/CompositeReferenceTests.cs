namespace Moltaro.Lattice.Tests.NestedValues.References;

public sealed class CompositeReferenceTests
{
    private static readonly Guid Owner = Guid.Parse("01000000-0000-0000-0000-000000000000");

    private static PrimaryKey Place(string name = "South", short number = -1, string code = "X", ulong unit = 5) =>
        PrimaryKey.Create(number, name, Owner, code, unit);

    private static PrimaryKey Alias(string name = "ſOUTH") => PrimaryKey.Create(-1L, name, Owner, "X", (byte)5);

    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData("Utf8", "Plain")]
    [InlineData("Utf16", "Plain")]
    [InlineData("Utf8", "Dictionary")]
    [InlineData("Utf16", "Dictionary")]
    public async Task A_reference_remains_a_standalone_key_when_its_target_is_absent_deleted_or_recreated(string encoding, string storage)
    {
        await using var master = await TestData.OpenMasterAsync(MasterAndChild.Loopback, Parcel.Schema(encoding, storage));
        var parcels = master.Set<Parcel>();
        var places = master.Set("Place");
        var target = new LatticeRecord(places.EntityType)
        {
            ["Name"] = "South",
            ["Number"] = -1,
            ["Owner"] = Owner,
            ["Code"] = "X",
            ["Unit"] = 5,
        };
        await parcels.InsertAsync(new Parcel { Id = 1, Required = Alias(), Optional = Place() });
        var reference = parcels.Get(1)!.Required;
        Assert.Equal(Place("ſOUTH"), reference);
        Assert.Null(places.Get(reference));
        await places.InsertAsync(target);
        await using var child = await TestData.OpenChildAsync(master.ListenUri!);
        var links = child.Set("Parcel");
        var destinations = child.Set("Place");
        Assert.Equal("South", destinations.Get(links.Get(1)!.Get<PrimaryKey>("Required"))!["Name"]);
        await destinations.DeleteAsync(Alias());
        Assert.Null(places.Get(reference));
        Assert.Equal(1, Assert.Single(links.Index("ByPlace").Find(IndexKey.Equal((object)Place(), 1)))["Id"]);
        Assert.Equal(Place(), parcels.Get(1)!.Optional);
        target["Name"] = "SOUTH";
        var session = new LatticeSession();
        await places.InsertAsync(target, session);
        Assert.Equal("SOUTH", (await destinations.GetAsync(reference, session)).Entity!["Name"]);
        Assert.Equal(Place("ſOUTH"), links.Get(1)!["Required"]);

        var detached = links.Get(1)!;
        detached["Required"] = Alias("south");
        detached["Optional"] = null;
        Assert.Equal(Place("south"), detached["Required"]);
        await links.ReplaceAsync(detached);
        Assert.Equal(Place("south"), parcels.Get(1)!.Required);
        Assert.Null(parcels.Get(1)!.Optional);
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public async Task The_index_orders_each_reference_as_one_field_and_enforces_uniqueness_only_when_present()
    {
        await using var database = await TestData.OpenMasterAsync(schema: Parcel.Schema());
        var parcels = database.Set<Parcel>();
        var records = database.Set("Parcel");
        var smaller = Guid.Parse("00000001-0000-0000-0000-000000000000");
        PrimaryKey[] ordered =
        [
            Place(number: short.MinValue), Place("A"), PrimaryKey.Create(-1, "South", smaller, "X", 5),
            Place(), Place(unit: ulong.MaxValue), Place(code: "x"), Place("Z"), Place(number: 0),
        ];
        for (var i = ordered.Length - 1; i >= 0; i--)
        {
            await parcels.InsertAsync(new Parcel { Id = i, Required = ordered[i], Optional = i == 3 ? Place() : null });
        }

        var index = parcels.Index("ByPlace");
        Assert.Equal(Enumerable.Range(0, ordered.Length), index.Find(IndexKey.All).Select(parcel => parcel.Id));
        Assert.Equal(3, Assert.Single(index.Find(IndexKey.Equal(Alias()))).Id);
        Assert.Equal(3, Assert.Single(records.Index("ByPlace").Find(IndexKey.Equal(Alias(), 3L)))["Id"]);
        var range = IndexKey.All.Range(IndexBound.Inclusive(Alias()), IndexBound.Exclusive(Place("Z")));
        Assert.Equal([3, 4, 5], index.Find(range).Select(parcel => parcel.Id));
        Assert.Throws<ArgumentException>(() => index.Find(IndexKey.Equal(-1, "South")));
        Assert.Throws<ArgumentException>(() => index.Find(IndexKey.Equal(PrimaryKey.Create(-1, "South"))));
        Assert.Throws<ArgumentException>(() => index.Find(IndexKey.Equal<PrimaryKey?>(null)));
        Assert.Throws<ArgumentException>(() => index.Find(IndexKey.Equal(Alias("\ud800"))));
        var optional = records.Index("ByOptional");
        Assert.Equal(ordered.Length - 1, optional.Find(IndexKey.Equal<PrimaryKey?>(null)).Count());
        Assert.Throws<ArgumentException>(() => optional.Find(IndexKey.Equal<int?>(null)));
        var update = records.CreateUpdate(0);
        update.Assign("Optional", Alias());
        var refusal = await TestData.ExpectErrorAsync(LatticeErrorEnum.UniqueConstraintViolation, () => update.CommitAsync());
        Assert.Equal("ByOptional", refusal.IndexName);
        Assert.Equal(0, refusal.AttemptedKey);
        Assert.Equal(3, Assert.Single(optional.Find(IndexKey.Equal(Alias())))["Id"]);
        Assert.Null(parcels.Get(0)!.Optional);
    }

    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData("Utf8", 63)]
    [InlineData("Utf8", 64)]
    [InlineData("Utf8", 65)]
    [InlineData("Utf16", 31)]
    [InlineData("Utf16", 32)]
    [InlineData("Utf16", 33)]
    [InlineData("Utf8", 70000)]
    [InlineData("Utf16", 70000)]
    public async Task Inline_and_shared_reference_parts_keep_their_own_boundaries_and_comparisons(string encoding, int length)
    {
        await using var database = await TestData.OpenMasterAsync(schema: Parcel.Schema(encoding));
        var parcels = database.Set<Parcel>();
        var name = new string('s', length);
        var code = "\0" + new string('c', length - 1);
        var key = Place(name, code: code);
        await parcels.InsertAsync(new Parcel { Id = 1, Required = key, Optional = key });
        var index = parcels.Index("ByOptional");
        Assert.Equal(key, Assert.Single(index.Find(IndexKey.Equal(Place(name.ToUpperInvariant(), code: code)))).Required);
        Assert.Empty(index.Find(IndexKey.Equal(Place(name, code: code[..^1] + "C"))));
        Assert.Empty(index.Find(IndexKey.Equal(Place(name[..^1] + "t", code: code))));
        var update = parcels.CreateUpdate(1);
        update.Assign("Optional", Place("", code: ""));
        await update.CommitAsync();
        Assert.Empty(index.Find(IndexKey.Equal(key)));
        Assert.Equal(1, Assert.Single(index.Find(IndexKey.Equal(Place("", code: "")))).Id);
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public async Task Collection_comparers_and_commands_use_each_target_field_and_keep_the_original_key_spelling()
    {
        await using var master = await TestData.OpenMasterAsync(MasterAndChild.Loopback, Parcel.Schema());
        var parcels = master.Set<Parcel>();
        var first = Place();
        var alias = Alias();
        var second = Place(code: "x");
        var point = PrimaryKey.Create(-2L, (byte)3);
        await parcels.InsertAsync(new Parcel
        {
            Id = 1,
            Required = first,
            Route = new Route { Destination = alias },
            Stops = [alias, null, first],
            Transfers = { [first] = null, [second] = alias },
            Seen = [first, alias, second, null],
            Grid = [PrimaryKey.Create(-2, 3), null],
        });
        await using var child = await TestData.OpenChildAsync(master.ListenUri!);
        var records = child.Set("Parcel");
        var held = records.Get(1)!;
        Assert.Equal(Place("ſOUTH"), held.Get<LatticeOwnedValue>("Route")!["Destination"]);
        Assert.Equal(1, Assert.Single(records.Index("ByRoute").Find(IndexKey.Equal(first)))["Id"]);
        Assert.Equal([Place("ſOUTH"), null, first], held.Get<List<PrimaryKey?>>("Stops"));
        Assert.Equal([point, null], held.Get<List<PrimaryKey?>>("Grid"));
        var seen = held.Get<HashSet<PrimaryKey?>>("Seen")!;
        Assert.Equal(3, seen.Count);
        Assert.Contains(null, seen);
        Assert.True(seen.TryGetValue(alias, out var stored));
        Assert.Equal(first, stored);
        var transfers = held.Get<Dictionary<PrimaryKey, PrimaryKey?>>("Transfers")!;
        Assert.Null(transfers[alias]);
        Assert.Equal(Place("ſOUTH"), transfers[second]);

        var edit = records.CreateUpdate(1);
        edit.MapSet("Transfers", alias, second);
        var again = edit.SetAdd("Seen", alias);
        edit.ListReplace("Stops", 1, alias);
        edit.ListAppend("Grid", point);
        edit.Assign("Route.Destination", second);
        await edit.CommitAsync();
        Assert.False(again.Changed);
        Assert.Null(transfers[alias]);
        foreach (var node in new[] { master, child })
        {
            var changed = node.Set<Parcel>().Get(1)!;
            Assert.Equal(first, changed.Transfers.Keys.Single(part => part.Get<string>(3) == "X"));
            Assert.Equal(second, changed.Transfers[alias]);
            Assert.Contains(alias, changed.Seen);
            Assert.Equal(Place("ſOUTH"), changed.Stops[1]);
            Assert.Equal([point, null, point], changed.Grid);
            Assert.Equal(second, changed.Route!.Destination);
            Assert.Empty(node.Set<Parcel>().Index("ByRoute").Find(IndexKey.Equal(alias)));
        }

        var remove = child.Set<Parcel>().CreateUpdate(1);
        remove.SetRemove("Seen", alias);
        remove.MapRemove("Transfers", alias);
        await remove.CommitAsync();
        Assert.DoesNotContain(first, parcels.Get(1)!.Seen);
        Assert.False(parcels.Get(1)!.Transfers.ContainsKey(first));
        Assert.True(parcels.Get(1)!.Transfers.ContainsKey(second));
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public async Task A_hashed_Map_and_Set_bind_all_parts_for_lookup_removal_and_insertion()
    {
        await using var database = await TestData.OpenMasterAsync(schema: Parcel.Schema());
        var parcels = database.Set<Parcel>();
        var parcel = new Parcel { Id = 1, Required = Place() };
        for (short i = 0; i < 9; i++)
        {
            var key = Place(number: i);
            parcel.Seen.Add(key);
            parcel.Transfers.Add(key, Place(number: (short)(i + 1)));
        }

        await parcels.InsertAsync(parcel);
        var records = database.Set("Parcel");
        for (var i = 0; i < 9; i++)
        {
            var alias = PrimaryKey.Create(i, "ſOUTH", Owner, "X", 5);
            Assert.True(records.TryView(1, alias, static (view, key) =>
            {
                Assert.True(view["Seen"].Set.Contains(key));
                Assert.True(view["Transfers"].Map.TryGetValue(key, out var transfer));
                return transfer.GetKeyPart(0).Get<short>();
            }, out var number));
            Assert.Equal(i + 1, number);
        }

        var remove = PrimaryKey.Create(4L, "SOUTH", Owner, "X", 5);
        var change = parcels.CreateUpdate(1);
        change.SetRemove("Seen", remove);
        change.MapRemove("Transfers", remove);
        change.SetAdd("Seen", Alias());
        change.MapSet("Transfers", Alias(), Place());
        await change.CommitAsync();
        var copy = parcels.Get(1)!;
        Assert.DoesNotContain(Place(number: 4), copy.Seen);
        Assert.DoesNotContain(Place(number: 4), copy.Transfers.Keys);
        Assert.Contains(Place(), copy.Seen);
        Assert.Equal(Place(), copy.Transfers[Place()]);
        Assert.Equal(9, copy.Transfers.Count);
        Assert.Equal(9, copy.Seen.Count);
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public async Task Wrong_shapes_fail_at_assignment_and_invalid_stored_content_fails_at_submission()
    {
        await using var database = await TestData.OpenMasterAsync(schema: Parcel.Schema());
        var parcels = database.Set<Parcel>();
        var records = database.Set("Parcel");
        await parcels.InsertAsync(new Parcel { Id = 1, Required = Place() });
        var record = records.Get(1)!;
        var command = records.CreateUpdate(1);
        var before = database.Position;
        record["Required"] = null;
        Assert.Null(record["Required"]);
        var missing = records.ReplaceAsync(record);
        await TestData.ExpectValidationFailedAsync("Required", () => missing);
        Assert.Equal(before, database.Position);
        record = records.Get(1)!;
        Assert.Equal(Place(), record["Required"]);

        Assert.Throws<ArgumentException>(() => command.Assign<PrimaryKey?>("Required", null));
        foreach (var bad in new[] { default(PrimaryKey), PrimaryKey.Create(1, "two"), PrimaryKey.Create(1, "A", Owner, "X", -1),
            PrimaryKey.Create(1, "A", "not a Guid", "X", 1) })
        {
            Assert.Throws<ArgumentException>(() => record["Optional"] = bad);
            Assert.Throws<ArgumentException>(() => command.Assign("Required", bad));
            Assert.Throws<ArgumentException>(() => command.MapSet("Transfers", bad, Place()));
            var invalid = parcels.ReplaceAsync(new Parcel { Id = 1, Required = bad });
            await TestData.ExpectErrorAsync(LatticeErrorEnum.ValidationFailed, () => invalid);
        }

        Assert.Equal(0, command.Count);
        var duplicate = new Dictionary<PrimaryKey, PrimaryKey?> { [Place()] = null, [Alias()] = null };
        Assert.Throws<ArgumentException>(() => record["Transfers"] = duplicate);
        await TestData.ExpectErrorAsync(LatticeErrorEnum.ValidationFailed, () =>
            parcels.ReplaceAsync(new Parcel { Id = 1, Required = Place(), Transfers = duplicate }));
        record.Get<List<PrimaryKey?>>("Stops")!.Add(default(PrimaryKey));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.ValidationFailed, () => records.ReplaceAsync(record));
        command.Assign("Required", Place("\ud800"));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.ValidationFailed, () => command.CommitAsync());
        Assert.Equal(Place(), parcels.Get(1)!.Required);
        Assert.Empty(parcels.Get(1)!.Stops);
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public async Task A_view_borrows_individual_parts_of_fields_and_collection_entries()
    {
        await using var database = await TestData.OpenMasterAsync(schema: Parcel.Schema());
        var records = database.Set("Parcel");
        var key = Place();
        await database.Set<Parcel>().InsertAsync(new Parcel
        {
            Id = 1,
            Required = key,
            Stops = [key, null],
            Seen = [key],
            Transfers = { [key] = key },
            Grid = [PrimaryKey.Create(7, 255)],
        });
        Assert.True(records.TryView(1, static view =>
        {
            var required = view["Required"];
            Assert.False(required.IsNull);
            Assert.True(view["Optional"].IsNull);
            Assert.Equal(-1, required.GetKeyPart(0).Get<short>());
            Assert.Equal("South", required.GetKeyPart(1).GetString());
            Assert.Equal(Owner, required.GetKeyPart(2).Get<Guid>());
            Assert.True(required.GetKeyPart(3).GetPart(0).SequenceEqual("X"u8));
            Assert.Equal(5UL, required.GetKeyPart(4).Get<ulong>());
            Assert.Equal(5, view["Stops"].List[0].GetKeyPart(1).ByteLength);
            Assert.True(view["Stops"].List[1].IsNull);
            Assert.True(view["Seen"].Set.Contains(Alias()));
            Assert.True(view["Transfers"].Map.TryGetValue(Alias(), out var destination));
            Assert.Equal(Owner, destination.GetKeyPart(2).Get<Guid>());
            return view["Grid"].List[0].GetKeyPart(1).Get<byte>();
        }, out var last));
        Assert.Equal(byte.MaxValue, last);

        Assert.Throws<InvalidOperationException>(() => records.TryView(1, static row => row["Optional"].GetKeyPart(0).IsNull, out _));
        Assert.Throws<InvalidOperationException>(() => records.TryView(1, static row => row["Id"].GetKeyPart(0).IsNull, out _));
        Assert.Throws<InvalidOperationException>(() => records.TryView(1, static row => row["Required"].Get<PrimaryKey>(), out _));
        Assert.Throws<InvalidOperationException>(() => records.TryView(1, static row => row["Required"].GetPart(0).Length, out _));
        Assert.Throws<InvalidOperationException>(() => records.TryView(1, static row => row["Required"].PartCount, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => records.TryView(1, static row => row["Required"].GetKeyPart(-1).IsNull, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => records.TryView(1, static row => row["Required"].GetKeyPart(5).IsNull, out _));
    }
}
