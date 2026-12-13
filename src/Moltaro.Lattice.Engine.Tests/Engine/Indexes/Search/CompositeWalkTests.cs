using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search;

public sealed class CompositeWalkTests
{
    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public async Task A_moved_or_reinserted_identity_counts_once_including_an_offset(int offset, bool reinsert)
    {
        await using var database = await EngineMaster.OpenAsync(CompositeRow.Schema());
        var rows = database.Set<CompositeRow>();
        for (byte code = 1; code <= 4; code++)
        {
            await rows.InsertAsync(new CompositeRow { Code = code, Rank = code });
        }

        var index = rows.Index("ByRank");
        var options = new LatticeFindOptions { Offset = offset };
        using var held = await HeldSearch<LatticeFindResult<CompositeRow>>.StartAsync(database,
            () => OwnThread.Wait(index.FindAsync(IndexKey.All, options)));
        await held.NextAsync();

        var key = PrimaryKey.Create(1, "ſOUTH", 2L, Guid.Empty, 1);
        if (reinsert)
        {
            await rows.DeleteAsync(key);
            await rows.InsertAsync(new CompositeRow { Name = "ſOUTH", Code = 1, Rank = 5 });
        }
        else
        {
            var update = rows.CreateUpdate(key);
            update.Assign("Rank", 5);
            await update.CommitAsync();
        }

        var result = await held.FinishAsync();
        Assert.Equal(Enumerable.Range(1, 4).Skip(offset), result.Items.Select(item => (int)item.Code));
        Assert.False(result.HasMore);
        Assert.Equal(5, rows.Get(key)!.Rank);
    }
}
