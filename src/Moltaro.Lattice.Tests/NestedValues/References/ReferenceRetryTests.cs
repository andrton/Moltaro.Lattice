namespace Moltaro.Lattice.Tests.NestedValues.References;

public sealed class ReferenceRetryTests
{
    private static readonly PrimaryKey Narrow = PrimaryKey.Create((short)-1, "South", Guid.Empty, "X", 5UL);
    private static readonly PrimaryKey Wide = PrimaryKey.Create(-1L, "South", Guid.Empty, "X", 5UL);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repeating_a_command_must_preserve_the_integer_types_of_each_supplied_reference(bool forwarded)
    {
        await using var master = await TestData.OpenMasterAsync(MasterAndChild.Loopback, Parcel.Schema());
        await master.Set<Parcel>().InsertAsync(new Parcel { Id = 1, Required = Narrow });
        await using var child = await TestData.OpenChildAsync(master.ListenUri!);
        var node = forwarded ? child : master;
        var records = node.Set("Parcel");

        LatticeUpdate Edit(PrimaryKey optional, PrimaryKey stop, PrimaryKey from, PrimaryKey to)
        {
            var edit = records.CreateUpdate(1);
            edit.Assign("Optional", optional);
            edit.Assign("Stops", new List<PrimaryKey?> { null, stop });
            edit.MapSet("Transfers", from, to);
            return edit;
        }

        var result = await Edit(Narrow, Narrow, Narrow, Narrow).CommitAsync();
        var retry = LatticeSession.ForRetry(result.OperationId);
        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () => Edit(Wide, Narrow, Narrow, Narrow).CommitAsync(retry));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () => Edit(Narrow, Wide, Narrow, Narrow).CommitAsync(retry));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () => Edit(Narrow, Narrow, Wide, Narrow).CommitAsync(retry));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () => Edit(Narrow, Narrow, Narrow, Wide).CommitAsync(retry));
        Assert.Equal(result, await Edit(Narrow, Narrow, Narrow, Narrow).CommitAsync(retry));
        Assert.Equal(result.Position, master.Position);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_full_save_binds_the_reference_supplied_by_class_or_by_name_before_normalization(bool forwarded)
    {
        await using var master = await TestData.OpenMasterAsync(MasterAndChild.Loopback, Parcel.Schema());
        await using var child = await TestData.OpenChildAsync(master.ListenUri!);
        var parcels = (forwarded ? child : master).Set<Parcel>();
        var records = (forwarded ? master : child).Set("Parcel");
        var result = await parcels.InsertAsync(new Parcel { Id = 1, Required = Wide });
        var retry = LatticeSession.ForRetry(result.OperationId);
        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () =>
            parcels.InsertAsync(new Parcel { Id = 1, Required = Narrow }, retry));

        var record = new LatticeRecord(records.EntityType)
        {
            ["Id"] = 1,
            ["Required"] = Narrow,
            ["Stops"] = new List<PrimaryKey?>(),
            ["Transfers"] = new Dictionary<PrimaryKey, PrimaryKey?>(),
            ["Seen"] = new HashSet<PrimaryKey?>(),
            ["Grid"] = new List<PrimaryKey?>(),
        };
        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () => records.InsertAsync(record, retry));
        record["Required"] = Wide;
        Assert.Equal(Narrow, record["Required"]);
        Assert.Equal(result, await records.InsertAsync(record, retry));
        Assert.Equal(Narrow, parcels.Get(1)!.Required);
        Assert.Equal(result.Position, master.Position);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_batch_binds_reference_widths_at_each_nested_position(bool forwarded)
    {
        await using var master = await TestData.OpenMasterAsync(MasterAndChild.Loopback, Parcel.Schema());
        await using var child = await TestData.OpenChildAsync(master.ListenUri!);
        var node = forwarded ? child : master;

        async ValueTask<LatticeWriteResult> SaveAsync(PrimaryKey destination, PrimaryKey stop, LatticeSession? session = null)
        {
            using var batch = node.CreateWriteBatch();
            batch.Insert(new Parcel
            {
                Id = 1,
                Required = Narrow,
                Route = new Route { Destination = destination },
                Stops = [null, stop],
            });
            return session is null ? await batch.CommitAsync() : await batch.CommitAsync(session);
        }

        var result = await SaveAsync(Narrow, Wide);
        var retry = LatticeSession.ForRetry(result.OperationId);
        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () => SaveAsync(Wide, Narrow, retry));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () => SaveAsync(Narrow, Narrow, retry));
        Assert.Equal(result, await SaveAsync(Narrow, Wide, retry));
        Assert.Equal(result.Position, master.Position);
        var parcel = node.Set<Parcel>().Get(1)!;
        Assert.Equal(Narrow, parcel.Route!.Destination);
        Assert.Equal([null, Narrow], parcel.Stops);
    }
}
