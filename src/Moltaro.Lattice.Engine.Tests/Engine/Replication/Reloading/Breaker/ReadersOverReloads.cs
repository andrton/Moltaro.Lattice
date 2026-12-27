using System.Collections.Concurrent;
using System.Globalization;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.PartialUpdates;
using Moltaro.Lattice.TestSupport.Positions;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.Breaker;

// Reads of every kind on one child of WritesOverLosses, whose writes only append to the lists of the items. So the list a
// read returns has to begin with every list that a read which had ended before it began returned, over any number of loads,
// and the other values of the item have to be those of its last number. A read of one item never fails; one of many steps
// can end with Unavailable, because its load has ended.
internal sealed class ReadersOverReloads(ILatticeDatabase child, IReadOnlyList<string> items)
{
    private static readonly string[] Kinds =
    [
        "get by class", "get by name", "get with its revision", "view by class", "view by name", "enumerate by class", "enumerate by name", "find by login", "find by city",
        "find by every city", "find with options",
    ];

    private readonly ILatticeSet<UpdateItem> _set = child.Set<UpdateItem>();

    private readonly ILatticeSet _records = child.Set("Item");

    private readonly ILatticeIndex<UpdateItem> _byLogin = child.Set<UpdateItem>().Index("ByLogin");

    private readonly ILatticeIndex<LatticeRecord> _byCity = child.Set("Item").Index("ByCity");

    private readonly ConcurrentDictionary<string, int[]> _seen = [];

    private readonly ConcurrentDictionary<string, int> _reads = [];

    private int _ended;

    private volatile bool _reading = true;

    // The reads of many steps that ended with their load.
    public int Ended => Volatile.Read(ref _ended);

    public string Describe() => $"{_reads.Values.Sum()} reads, {Ended} of them ended with their load";

    public void Stop() => _reading = false;

    // On the thread of the caller, until it is stopped or a read is wrong.
    public void Run(Random random)
    {
        while (_reading)
        {
            var kind = Kinds[random.Next(Kinds.Length)];
            Read(kind, items[random.Next(items.Count)]);
            _reads.AddOrUpdate(kind, 1, static (_, count) => count + 1);

            // Without a pause a reader leaves nothing for the others on one processor.
            if (random.Next(4) == 0)
            {
                Thread.Sleep(random.Next(2));
            }
        }
    }

    // The position never goes back in one history, whatever is lost and loaded again.
    public void Watch()
    {
        ulong last = 0;
        while (_reading)
        {
            if (child.GetLocalStatus().Position is { } position)
            {
                var sequence = PositionSequence.Of(position);
                Assert.True(sequence >= last, $"The child was at {last} and then at {sequence}.");
                last = sequence;
            }

            Thread.Sleep(1);
        }
    }

    private void Read(string kind, string id)
    {
        var before = _seen.ToDictionary();
        switch (kind)
        {
            case "get by class":
                Check(kind, before, _set.Get(id));
                break;
            case "get by name":
                Check(kind, before, _records.Get(id));
                break;
            case "get with its revision":
                Assert.True(_set.TryGet(id, out var item, out _));
                Check(kind, before, item);
                break;
            case "view by class":
                Assert.True(_set.TryView(id, static (ItemView view) => ValuesOf(view.Id.GetString(), view.Login.GetString(), view.Home.Value.City.GetString(), view.Scores.Value), out var viewed));
                Check(kind, before, viewed);
                break;
            case "view by name":
                Assert.True(_records.TryView(id, static view => ValuesOf(view["Id"].GetString(), view["Login"].GetString(), view["Home"].Owned["City"].GetString(), view["Scores"].List), out var named));
                Check(kind, before, named);
                break;
            case "enumerate by class":
                CheckAll(kind, before, _set.Enumerate());
                break;
            case "enumerate by name":
                CheckAll(kind, before, _records.Enumerate());
                break;
            case "find by login":
                // Its login can have changed since.
                foreach (var found in Steps(_byLogin.Find(IndexKey.Equal(LoginOf(id, before.GetValueOrDefault(id, []))))))
                {
                    Assert.Equal(id, found.Id);
                    Check(kind, before, found);
                }

                break;
            case "find by city":
                foreach (var found in Steps(_byCity.Find(IndexKey.Equal($"city {id.Length % 7}"))))
                {
                    Check(kind, before, found);
                }

                break;
            case "find by every city":
                // An item can move from one city to another before the search is there.
                foreach (var found in Steps(_byCity.Find(IndexKey.All)))
                {
                    Check(kind, before, found);
                }

                break;
            default:
                try
                {
                    foreach (var found in _byCity.Find(IndexKey.All, new LatticeFindOptions { Reverse = true, Limit = 5 }).Items)
                    {
                        Check(kind, before, found);
                    }
                }
                catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.Unavailable)
                {
                    Interlocked.Increment(ref _ended);
                }

                break;
        }
    }

    // No item is ever deleted, so an enumeration that comes to its end has met each of them.
    private void CheckAll(string kind, Dictionary<string, int[]> before, IEnumerable<object> all)
    {
        var complete = true;
        var met = new HashSet<string>();
        foreach (var item in Steps(all, () => complete = false))
        {
            Assert.True(met.Add(Check(kind, before, item)), $"The read '{kind}' met an item twice.");
        }

        Assert.True(!complete || items.All(met.Contains), $"The read '{kind}' ended and had met {string.Join(", ", met.Order())} alone.");
    }

    private IEnumerable<T> Steps<T>(IEnumerable<T> read, Action? ended = null)
    {
        using var steps = read.GetEnumerator();
        while (true)
        {
            try
            {
                if (!steps.MoveNext())
                {
                    yield break;
                }
            }
            catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.Unavailable)
            {
                Interlocked.Increment(ref _ended);
                ended?.Invoke();
                yield break;
            }

            yield return steps.Current;
        }
    }

    private string Check(string kind, Dictionary<string, int[]> before, object? read)
    {
        var item = read switch
        {
            UpdateItem found => new Values(found.Id, found.Login, found.Home!.City, [.. found.Scores!]),
            LatticeRecord record => new Values(record.Get<string>("Id")!, record.Get<string>("Login")!, record.Get<LatticeOwnedValue>("Home")!.Get<string>("City")!, [.. record.Get<List<int>>("Scores")!]),
            Values values => values,
            _ => throw new ArgumentOutOfRangeException(nameof(read), read, $"The read '{kind}' found no item."),
        };

        if (!items.Contains(item.Id))
        {
            return item.Id;
        }

        var had = before.GetValueOrDefault(item.Id, []);
        Assert.True(item.Scores.AsSpan().StartsWith(had),
            $"The read '{kind}' of {item.Id} found {item.Scores.Length} numbers up to {item.Scores.LastOrDefault()}, after a read had found {had.Length} up to {had.LastOrDefault()}.");
        Assert.Equal(LoginOf(item.Id, item.Scores), item.Login);
        Assert.Equal(item.Scores.Length == 0 ? "Oslo" : $"city {item.Scores[^1] % 7}", item.City);
        _seen.AddOrUpdate(item.Id, item.Scores, (_, longest) => item.Scores.Length > longest.Length ? item.Scores : longest);
        return item.Id;
    }

    // As WritesOverLosses writes it with each number.
    private static string LoginOf(string id, int[] scores) =>
        scores.Length == 0 ? id : string.Create(CultureInfo.InvariantCulture, $"{id["item ".Length..]} {scores[^1]}");

    private static Values ValuesOf(string id, string login, string city, scoped LatticeListView scores)
    {
        var numbers = new int[scores.Count];
        for (var place = 0; place < numbers.Length; place++)
        {
            numbers[place] = scores[place].Get<int>();
        }

        return new Values(id, login, city, numbers);
    }

    private sealed record Values(string Id, string Login, string City, int[] Scores);
}
