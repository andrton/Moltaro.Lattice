using Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.Relays;
using Moltaro.Lattice.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.SmallLeaves;

// One node and reads of it, each of which stops at every switch while the publications of the node take the steps a seed draws
// (SteppedPublications). The number read is a separator of the tree more often than not, so its walk goes over two leaves.
internal sealed class SteppedRead : IAsyncDisposable
{
    private const int MostSteps = 16;

    // A read that finds nothing written any more ends in the look it is in or in the one after it.
    private const int MostOffersAtRest = 24;

    private readonly LeafNodes _nodes;

    private readonly Crowd _crowd;

    private readonly SteppedPublications _publications;

    private readonly Random _random;

    private readonly string _name;

    // The roots the read has met.
    private readonly HashSet<RootHandle> _met = [];

    private int _stepsLeft;

    private int _offersAtRest;

    private SteppedRead(LeafNodes nodes, string name, int seed, int reads)
    {
        _nodes = nodes;
        _name = name;
        _random = new Random(seed);
        _crowd = new Crowd(nodes.Master, _random, (reads + 1) * (MostSteps + 4));
        _publications = new SteppedPublications(nodes, _crowd, _random);
    }

    // The offers of the switch in the read that is made.
    public int Offers { get; private set; }

    // Reads that found nobody.
    public int Absent { get; private set; }

    // Reads all through which somebody had the number, and not the same berth.
    public int HandedOn { get; private set; }

    public int MostOffers { get; private set; }

    public EngineDatabase Reader => _nodes.Reader;

    public static async Task<SteppedRead> OpenAsync(string node, int seed, int reads) =>
        new(await LeafNodes.OpenAsync(node), $"The {node}, seed {seed}", seed, reads);

    // One read by the function given, which is told the number. Null when its answer was so at a position from the one the node
    // had before the read to the one it had after it, otherwise what happened.
    public async Task<string?> ReadAsync(int number, Func<long, SlotOwner> read)
    {
        _publications.Told.Clear();
        _crowd.Focus = NextFocus();
        var focus = _crowd.Focus;

        for (var step = _random.Next(3); step > 0; step--)
        {
            await _publications.StepAsync();
        }

        _stepsLeft = _random.Next(3) == 0 ? _random.Next(1, MostSteps + 1) : _random.Next(1, 5);
        (_offersAtRest, Offers) = (0, 0);
        _met.Clear();
        Reader.ArmReadSwitch(Offered);

        (SlotOwner Answer, long Before, long After) made;

        try
        {
            made = await OwnThread.Run(() =>
            {
                var before = (long)Reader.Position.Sequence;
                var answer = read(focus);

                return (answer, before, (long)Reader.Position.Sequence);
            }).WaitAsync(Bound);
        }
        catch (Exception failure)
        {
            Reader.ArmReadSwitch(static _ => { });
            await _publications.AbandonAsync();
            throw new InvalidOperationException($"{_name}, read {number}, of {focus}, failed after: {string.Join("; ", _publications.Told)}.", failure);
        }

        Reader.ArmReadSwitch(static _ => { });
        await _publications.FinishAsync();
        Count(focus, made.Answer, made.Before, made.After);

        return _crowd.Owners.Had(Crowd.PlaceOf(focus), made.Answer, made.Before, made.After)
            ? null
            : $"{_name}, read {number}: {focus} had {made.Answer} by the read between position {made.Before} and position {made.After} of the node, and "
                + $"{_crowd.Owners.Describe(Crowd.PlaceOf(focus), made.Before, made.After)}. The steps: {string.Join("; ", _publications.Told)}.";
    }

    public ValueTask DisposeAsync() => _nodes.DisposeAsync();

    private void Offered(RootHandle root)
    {
        Offers++;
        _publications.Told.Add($"offer {Offers} of {(root == default ? "no root" : root)} at {Reader.Position.Sequence}");

        if (_stepsLeft == 0)
        {
            Assert.True(++_offersAtRest <= MostOffersAtRest, "The read goes on though nothing is written any more.");
        }

        for (var step = _random.Next(4); step > 0 && _stepsLeft > 0; step--)
        {
            _stepsLeft--;
            OwnThread.Run(_publications.StepAsync).WaitAsync(Bound).GetAwaiter().GetResult();
        }

        if (root != default)
        {
            _met.Add(root);
        }

        _publications.LetTheReadGo(root != default ? [root] : _met);
        Reader.ArmReadSwitch(Offered);
    }

    private long NextFocus()
    {
        var separators = LeafSchema.TreeOf(Reader).Separators;

        return separators.Count > 0 && _random.Next(5) > 0 ? separators[_random.Next(separators.Count)] : _random.Next(1, Crowd.Numbers + 1);
    }

    private void Count(long focus, SlotOwner answer, long before, long after)
    {
        var owners = new HashSet<long>();

        for (var sequence = before; sequence <= after; sequence++)
        {
            owners.Add(_crowd.Owners.At(Crowd.PlaceOf(focus), sequence).Id);
        }

        Absent += answer.Id == 0 ? 1 : 0;
        HandedOn += owners.Count > 1 && !owners.Contains(0) ? 1 : 0;
        MostOffers = Math.Max(MostOffers, Offers);
    }
}
