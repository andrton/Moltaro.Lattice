using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.ReloadSchema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// Every kind of read of the entries of a child, through the sets and the index handles this object took when it was made, so
// that a read after a reload goes through what the application got before it. A read is given by its name, and returns the
// rounds of the entries it found.
internal sealed class EntryReads
{
    private const string ByClass = " by class";

    private const string ByName = " by name";

    // One step of the engine each.
    private static readonly string[] Single =
    [
        "get", "get with its revision", "view", "view with a state",
        "get by a unique key", "get by a unique key with its revision", "view by a unique key", "view by a unique key with a state",
    ];

    private const string BySet = "find by a set of values";

    private const string PagedBySet = "find with options by a set of values";

    // Added to one of the two: conditions of two indexes, made when this object was, that every entry matches in every round.
    private const string WithConditions = " and conditions";

    // One step for each entry. A set holds the login of every entry, so each step is that of another value.
    private static readonly string[] Lazy = ["enumerate", "find by a unique index", "find by an ordered index", "find by a range", "find by a whole index", BySet, BySet + WithConditions];

    // Several steps within one call.
    private static readonly string[] Paged = ["find with options", PagedBySet, PagedBySet + WithConditions];

    private readonly ILatticeSet<Entry> _entries;

    private readonly ILatticeSet _records;

    private readonly ILatticeIndex<Entry> _byLogin;

    private readonly ILatticeIndex<Entry> _byArea;

    private readonly ILatticeIndex<LatticeRecord> _recordsByLogin;

    private readonly ILatticeIndex<LatticeRecord> _recordsByArea;

    private readonly LatticeIndexCondition<Entry>[] _conditions;

    private readonly LatticeIndexCondition<LatticeRecord>[] _recordConditions;

    public EntryReads(EngineDatabase node)
    {
        _entries = node.Set<Entry>();
        _records = node.Set("Entry");
        _byLogin = _entries.Index("ByLogin");
        _byArea = _entries.Index("ByArea");
        _recordsByLogin = _records.Index("ByLogin");
        _recordsByArea = _records.Index("ByArea");
        _conditions = [_byArea.Condition(AnyRound), _byLogin.Condition(EveryLogin)];
        _recordConditions = [_recordsByArea.Condition(AnyRound), _recordsByLogin.Condition(EveryLogin)];
    }

    public static IEnumerable<string> SingleKinds => Both(Single);

    public static IEnumerable<string> LazyKinds => Both(Lazy);

    public static IEnumerable<string> Kinds => Both([.. Single, .. Lazy, .. Paged]);

    public static TheoryData<string> OfLazyKinds => [.. LazyKinds];

    public static TheoryData<string> OfKinds => [.. Kinds];

    public static bool IsView(string kind) => kind.StartsWith("view", StringComparison.Ordinal);

    // How many entries the read finds.
    public static int CountOf(string kind) => SingleKinds.Contains(kind) || kind.StartsWith("find by a unique index", StringComparison.Ordinal) ? 1 : Entries;

    // Whether it searches ByArea, whose key holds the round, so that a round applied meanwhile can move an entry past it.
    public static bool IsByArea(string kind) => kind.StartsWith("find", StringComparison.Ordinal) && CountOf(kind) > 1 && !IsBySet(kind);

    private static bool IsBySet(string kind) => kind.StartsWith(BySet, StringComparison.Ordinal) || kind.StartsWith(PagedBySet, StringComparison.Ordinal);

    // The whole read on a thread of its own, for a test that expects it to end without a wait for the clock of the reload.
    public Task<long[]> ReadAsync(string kind) => Begin(kind).WaitAsync(TestWait.Bound);

    // The same for a read that may wait: the test awaits it.
    public Task<long[]> Begin(string kind) => ReadingThread.Run(() => Read(kind));

    // A read of one entry.
    public Task<long> BeginOne(string kind) => ReadingThread.Run(() => ReadOne(kind));

    // A view of one entry whose callback runs the action before it reads.
    public Task<long> BeginView(bool byName, Action before) => ReadingThread.Run(() =>
    {
        long round;
        var found = byName
            ? _records.TryView(1L, view =>
            {
                before();
                return ViewedRound(view);
            }, out round)
            : _entries.TryView(1L, (EntryView view) =>
            {
                before();
                return ViewedRound(view);
            }, out round);
        Assert.True(found, "The entry was not found.");
        return round;
    });

    // The whole read, on the thread of the caller.
    public long[] Read(string kind)
    {
        if (SingleKinds.Contains(kind))
        {
            return [ReadOne(kind)];
        }

        if (kind.StartsWith("find with options", StringComparison.Ordinal))
        {
            return Find(kind);
        }

        var rounds = new List<long>();
        var returned = new HashSet<long>();
        using var steps = Start(kind);
        while (steps.MoveNext())
        {
            rounds.Add(RoundOnce(kind, returned, steps.Current));
        }

        return [.. rounds];
    }

    // The steps of a lazy read, each one step of the engine, also after one that failed.
    public IEnumerator<object> Start(string kind) => kind switch
    {
        "enumerate" + ByClass => _entries.Enumerate().GetEnumerator(),
        "enumerate" + ByName => _records.Enumerate().GetEnumerator(),
        "find by a unique index" + ByClass => _byLogin.Find(IndexKey.Equal(LoginOf(1))).GetEnumerator(),
        "find by a unique index" + ByName => _recordsByLogin.Find(IndexKey.Equal(LoginOf(1))).GetEnumerator(),
        "find by an ordered index" + ByClass => _byArea.Find(IndexKey.Equal(Area)).GetEnumerator(),
        "find by an ordered index" + ByName => _recordsByArea.Find(IndexKey.Equal(Area)).GetEnumerator(),
        "find by a range" + ByClass => _byArea.Find(AnyRound).GetEnumerator(),
        "find by a range" + ByName => _recordsByArea.Find(AnyRound).GetEnumerator(),
        "find by a whole index" + ByClass => _byArea.Find(IndexKey.All).GetEnumerator(),
        "find by a whole index" + ByName => _recordsByArea.Find(IndexKey.All).GetEnumerator(),
        BySet + ByClass => _byLogin.Find(EveryLogin).GetEnumerator(),
        BySet + ByName => _recordsByLogin.Find(EveryLogin).GetEnumerator(),
        BySet + WithConditions + ByClass => _byLogin.Find(EveryLogin, _conditions).GetEnumerator(),
        BySet + WithConditions + ByName => _recordsByLogin.Find(EveryLogin, _recordConditions).GetEnumerator(),
        _ => throw NoSuch(kind),
    };

    // The round of an entry that a read of many steps returned. It returns none twice, which would hide one it missed.
    public static long RoundOnce(string kind, HashSet<long> returned, object entity)
    {
        Assert.True(returned.Add(IdOf(entity)), $"The read '{kind}' returned the entry {IdOf(entity)} twice.");
        return RoundOf(entity);
    }

    // Every kind of read finds one load, whole.
    public async Task ExpectRoundAsync(long round)
    {
        foreach (var kind in Kinds)
        {
            ExpectRound(kind, round, await ReadAsync(kind));
        }
    }

    // One load, whole: every entry of the round and nothing else.
    public static void ExpectRound(string kind, long round, long[] read) =>
        Assert.True(read.Length == CountOf(kind) && read.All(found => found == round),
            $"The read '{kind}' found {read.Length} entries of the rounds {string.Join(' ', read.Distinct())}, not {CountOf(kind)} of the round {round}.");

    // One load, whole, whichever it is.
    public static long OneRound(string kind, long[] read)
    {
        ExpectRound(kind, read[0], read);
        return read[0];
    }

    // The next step of a lazy read is refused. It runs on a thread of its own, since it must not wait.
    public static async Task ExpectEndedAsync(string kind, IEnumerator<object> steps)
    {
        var step = OwnThread.Run(() => (Moved: steps.MoveNext(), Of: steps.Current));
        var failure = await Assert.ThrowsAsync<LatticeException>(() => step.WaitAsync(TestWait.Bound));
        Assert.True(failure.Error == LatticeErrorEnum.Unavailable, $"The read '{kind}' ended with {failure.Error}: {failure.Message}");
    }

    private static IndexKey FirstLogin => IndexKey.Equal(LoginOf(1));

    private static IndexKey AnyRound => IndexKey.Equal(Area).Range(IndexBound.Inclusive(0L), null);

    private static IndexKey EveryLogin => IndexKey.In<string>([.. Enumerable.Range(1, Entries).Select(id => LoginOf(id))]);

    private long ReadOne(string kind)
    {
        switch (kind)
        {
            case "get" + ByClass:
                return RoundOf(Found(_entries.Get(1L)));
            case "get" + ByName:
                return RoundOf(Found(_records.Get(1L)));
            case "get with its revision" + ByClass:
                Assert.True(_entries.TryGet(1L, out var entry, out _), "The entry was not found.");
                return RoundOf(entry);
            case "get with its revision" + ByName:
                Assert.True(_records.TryGet(1L, out var record, out _), "The entry was not found.");
                return RoundOf(record);
            case "view" + ByClass:
                Assert.True(_entries.TryView(1L, static (EntryView view) => ViewedRound(view), out var viewed), "The entry was not found.");
                return viewed;
            case "view" + ByName:
                Assert.True(_records.TryView(1L, static view => ViewedRound(view), out var viewedByName), "The entry was not found.");
                return viewedByName;
            case "view with a state" + ByClass:
                Assert.True(_entries.TryView(1L, 1L, static (EntryView view, long one) => ViewedRound(view) * one, out var withState), "The entry was not found.");
                return withState;
            case "view with a state" + ByName:
                Assert.True(_records.TryView(1L, 1L, static (view, one) => ViewedRound(view) * one, out var withStateByName), "The entry was not found.");
                return withStateByName;
            case "get by a unique key" + ByClass:
                return RoundOf(Found(_byLogin.Get(FirstLogin)));
            case "get by a unique key" + ByName:
                return RoundOf(Found(_recordsByLogin.Get(FirstLogin)));
            case "get by a unique key with its revision" + ByClass:
                Assert.True(_byLogin.TryGet(FirstLogin, out var owner, out _), "The entry was not found.");
                return RoundOf(owner);
            case "get by a unique key with its revision" + ByName:
                Assert.True(_recordsByLogin.TryGet(FirstLogin, out var ownerByName, out _), "The entry was not found.");
                return RoundOf(ownerByName);
            case "view by a unique key" + ByClass:
                Assert.True(_byLogin.TryView(FirstLogin, static (EntryView view) => ViewedRound(view), out var viewedOwner), "The entry was not found.");
                return viewedOwner;
            case "view by a unique key" + ByName:
                Assert.True(_recordsByLogin.TryView(FirstLogin, static (LatticeRecordView view) => ViewedRound(view), out var viewedOwnerByName), "The entry was not found.");
                return viewedOwnerByName;
            case "view by a unique key with a state" + ByClass:
                Assert.True(_byLogin.TryView(FirstLogin, 1L, static (EntryView view, long one) => ViewedRound(view) * one, out var ownerWithState), "The entry was not found.");
                return ownerWithState;
            case "view by a unique key with a state" + ByName:
                Assert.True(_recordsByLogin.TryView(FirstLogin, 1L, static (LatticeRecordView view, long one) => ViewedRound(view) * one, out var ownerWithStateByName), "The entry was not found.");
                return ownerWithStateByName;
            default:
                throw NoSuch(kind);
        }
    }

    // A page of every entry, made of a step for each and of one more that looks for another match.
    private long[] Find(string kind)
    {
        var options = new LatticeFindOptions { Reverse = true, Limit = Entries };
        var returned = new HashSet<long>();
        var bySet = IsBySet(kind);
        var hasConditions = kind.StartsWith(PagedBySet + WithConditions, StringComparison.Ordinal);
        var key = bySet ? EveryLogin : IndexKey.Equal(Area);

        if (kind.EndsWith(ByClass, StringComparison.Ordinal))
        {
            var index = bySet ? _byLogin : _byArea;
            var found = hasConditions ? index.Find(key, options, _conditions) : index.Find(key, options);
            Assert.False(found.HasMore);
            return [.. found.Items.Select(entry => RoundOnce(kind, returned, entry))];
        }

        var ofRecords = bySet ? _recordsByLogin : _recordsByArea;
        var records = hasConditions ? ofRecords.Find(key, options, _recordConditions) : ofRecords.Find(key, options);
        Assert.False(records.HasMore);
        return [.. records.Items.Select(record => RoundOnce(kind, returned, record))];
    }

    private static long ViewedRound(scoped EntryView view) =>
        Checked(view.Id, view.Round, view.Login.GetString(), view.Text.GetString(), view.Data.GetPart(0), view.Data.ByteLength);

    private static long ViewedRound(scoped LatticeRecordView view) =>
        Checked(view["Id"].Get<long>(), view["Round"].Get<long>(), view["Login"].GetString(), view["Text"].GetString(), view["Data"].GetPart(0), view["Data"].ByteLength);

    private static object Found(object? entity)
    {
        Assert.True(entity is not null, "The entry was not found.");
        return entity;
    }

    private static IEnumerable<string> Both(IEnumerable<string> reads) => reads.SelectMany(read => new[] { read + ByClass, read + ByName });

    private static ArgumentOutOfRangeException NoSuch(string kind) => new(nameof(kind), kind, "No such kind of read.");
}
