namespace Moltaro.Lattice.Tests.Indexes.BeginsWith.Probes;

// One database of BeginningsProbes: random pages whose texts go round a few stems, questions between random writes, and then
// the same of a child, whose indexes were built from a load and not by writes one after the other.
internal sealed class PageRound(string encoding, int seed)
{
    private readonly Random _random = new(seed);

    private readonly SpellingMaker _maker = new(new Random(~seed), encoding == "Utf8");

    private readonly LatticeSchema _schema = PageSchema.Compile(encoding);

    private readonly Dictionary<long, Page> _pages = [];

    private readonly List<Spelling> _stems = [];

    // A text of several chunks is dear to copy, so that few pages have one.
    private Spelling? _large;

    private int _largeLeft;

    private long _lastId;

    public int Asked { get; private set; }

    public int Matched { get; private set; }

    public async Task RunAsync()
    {
        _stems.AddRange(Enumerable.Range(0, 4).Select(_ => _maker.Stem()));

        if (_random.Next(3) == 0)
        {
            (_large, _largeLeft) = (_maker.LargeStem(), 6);
        }

        await using var master = await TestDatabases.OpenListeningMasterAsync(_schema);
        await WriteAsync(master, inserts: 50, changes: 0);

        for (var turn = 1; turn <= 4; turn++)
        {
            Ask(master, $"the master, turn {turn}", 40);
            await WriteAsync(master, _random.Next(1, 5), _random.Next(1, 25));
        }

        await using var child = await TestDatabases.OpenChildAsync(master);
        Ask(child, "the child after its load", 30);
        await child.WaitForPositionAsync(await WriteAsync(master, _random.Next(1, 5), _random.Next(1, 25)), TestWait.Bound);
        Ask(child, "the child after a write", 15);
        Ask(master, "the master in the end", 15);
    }

    private void Ask(ILatticeDatabase node, string where, int questions)
    {
        IReadOnlyList<Page> pages = [.. _pages.Values];

        for (var number = 1; number <= questions; number++)
        {
            var question = PageQuestion.Next(_random, _maker, pages);
            PageQuestion[] conditions = [.. Enumerable.Range(0, Math.Max(0, _random.Next(5) - 2)).Select(_ => PageQuestion.Next(_random, _maker, pages))];
            var found = PageAnswer.Expect($"{encoding}, seed {seed}, {where}, question {number}", node.Set(PageSchema.EntityType), pages, question, conditions, _random);

            Asked++;
            Matched += found > 0 ? 1 : 0;
        }
    }

    private async Task<LatticePosition> WriteAsync(ILatticeDatabase master, int inserts, int changes)
    {
        using var batch = master.CreateWriteBatch();
        var ids = _pages.Keys.ToArray();
        _random.Shuffle(ids);

        for (var insert = 0; insert < inserts; insert++)
        {
            var page = NextPage(++_lastId);
            _pages[page.Id] = page;
            batch.Insert(page.ToRecord(_schema));
        }

        foreach (var id in ids.Take(changes))
        {
            switch (_random.Next(4))
            {
                case 0:
                    _pages.Remove(id);
                    batch.Delete(PageSchema.EntityType, id);
                    break;

                case 1:
                    _pages[id] = NextPage(id);
                    batch.Replace(_pages[id].ToRecord(_schema));
                    break;

                default:
                    _pages[id] = _pages[id] with { Exact = NextText(), Folded = NextText() };
                    var update = master.Set(PageSchema.EntityType).CreateUpdate(id);
                    update.Assign("Exact", _pages[id].Exact?.Text);
                    update.Assign("Folded", _pages[id].Folded?.Text);
                    batch.Update(update);
                    break;
            }
        }

        return (await batch.CommitAsync().AsTask().WaitAsync(TestWait.Bound)).Position;
    }

    private Page NextPage(long id) => new(id)
    {
        Kind = NextText(),
        Exact = NextText(),
        Folded = NextText(),
        Region = NextText(),
        Numbers = [_random.Next(2), _random.Next(2), _random.Next(2), _random.Next(2)],
        Words = [.. Several(NextText)],
        Codes = [.. Several(NextText).OfType<Spelling>().DistinctBy(code => code.Text)],
        Lines = [.. Several(() => _random.Next(8) == 0 ? null : new PageLine(NextText(), NextText(), _random.Next(3)))],
        Names = [.. Several(NextText).OfType<Spelling>().Distinct(EqualWithoutCase).Select(key => (key, NextText()))],
    };

    private static IEqualityComparer<Spelling> EqualWithoutCase { get; } =
        EqualityComparer<Spelling>.Create((left, right) => left!.Compare(right!, ignoresCase: true) == 0, _ => 0);

    private IEnumerable<T> Several<T>(Func<T> next) => Enumerable.Range(0, _random.Next(6) == 0 ? _random.Next(9, 14) : _random.Next(5)).Select(_ => next());

    private Spelling? NextText()
    {
        if (_random.Next(8) == 0)
        {
            return null;
        }

        if (_large is not null && _largeLeft > 0 && _random.Next(20) == 0)
        {
            _largeLeft--;

            return _maker.Around(_large);
        }

        return _maker.Around(_stems[_random.Next(_stems.Count)]);
    }
}
