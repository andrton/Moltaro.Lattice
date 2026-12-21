using System.Buffers;
using System.Diagnostics;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Storage;

public sealed class RoundTripTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact]
    public async Task A_full_group_and_an_empty_group_each_reach_PostgreSQL_in_one_round_trip()
    {
        var provider = database.Provider("round_trip");
        var group = Enumerable.Range(1, 32)
            .Select(value => ProviderWrites.Success(ProviderWrites.Admission((byte)value)))
            .ToArray();
        group[1] = group[1] with { Effects = null };
        group[2] = group[2] with { Effects = new ReadOnlySequence<byte>(new byte[200 * 1024]) };
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(1, await RoundTripsAsync(() => session.CommitAsync(0, 0, new byte[] { 1 }, default, ProgressReports.Ignored, token)));
            Assert.Equal(1, await RoundTripsAsync(() => session.CommitAsync(0, 31, new byte[] { 2 }, group, ProgressReports.Ignored, token)));
            Assert.Equal(31ul, (await session.FindReceiptAsync(group[^1].Admission.OperationId, token))?.Sequence);
        }, create: true);
    }

    // Npgsql traces each command or batch it sends as one activity. Only the
    // activities under this parent belong to the call; other tests run alongside.
    private static async Task<int> RoundTripsAsync(Func<ValueTask<ulong>> commit)
    {
        using var parent = new Activity("lattice.group").Start();
        var trace = parent.TraceId;
        var count = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> options) => options.Parent.TraceId == trace
                ? ActivitySamplingResult.AllData
                : ActivitySamplingResult.None,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == trace)
                {
                    Interlocked.Increment(ref count);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        await commit();
        return Volatile.Read(ref count);
    }
}
