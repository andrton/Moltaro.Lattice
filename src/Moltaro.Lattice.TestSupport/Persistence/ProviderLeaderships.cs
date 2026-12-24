using Xunit;

namespace Moltaro.Lattice.TestSupport.Persistence;

// The line of leaderships that a store gives at each open (LatticePersistenceHead.Leaderships): the entries before the
// one of this open, and what the provider makes of the random half it is given.
public static class ProviderLeaderships
{
    // Two of the opens write nothing, and the last of them takes the random half of the one before it again: the entry
    // of each is replaced, its place in the order is not taken twice. The random half has no part in the order.
    public static async Task LineAsync(ILatticePersistenceProvider provider)
    {
        Assert.Equal([Entry(1, 7, start: 0)], await LeadAsync(provider, 7, writes: false, create: true));
        Assert.Equal([Entry(2, uint.MaxValue, start: 0)], await LeadAsync(provider, uint.MaxValue, writes: true));
        Assert.Equal([Entry(2, uint.MaxValue, start: 0), Entry(3, 0, start: 1)], await LeadAsync(provider, 0, writes: false));
        Assert.Equal([Entry(2, uint.MaxValue, start: 0), Entry(4, 0, start: 1)], await LeadAsync(provider, 0, writes: true));
        Assert.Equal([Entry(2, uint.MaxValue, start: 0), Entry(4, 0, start: 1), Entry(5, 9, start: 2)], await LeadAsync(provider, 9, writes: false));
    }

    // The entry of the open that took the given place in the order, 1 for the first.
    public static LatticePersistenceLeadership Entry(long place, uint nonce, ulong start) => new((place << 32) | nonce, start);

    // Leads the store once, with one commit or none, and returns the line that the open gave.
    private static async Task<LatticePersistenceLeadership[]> LeadAsync(ILatticePersistenceProvider provider, uint nonce, bool writes, bool create = false)
    {
        LatticePersistenceLeadership[] line = [];
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            line = session.HeadAtOpen.Leaderships.ToArray();
            if (writes)
            {
                var sequence = session.HeadAtOpen.Sequence;
                var group = new[] { ProviderWrites.Success(ProviderWrites.Admission((byte)(sequence + 1))) };
                await session.CommitAsync(sequence, (long)sequence + 1, new byte[] { 1 }, group, ProgressReports.Ignored, token);
            }
        }, create, nonce);

        return line;
    }
}
