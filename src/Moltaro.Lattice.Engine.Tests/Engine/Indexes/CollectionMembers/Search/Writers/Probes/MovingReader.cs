using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search.Writers.Probes.MovingSchema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search.Writers.Probes;

// Asks one search after the other on one node and judges each answer by the states that every entity can have had meanwhile:
// from the version that had completed before the search began, or that a read of a child found, to the last one begun when it
// was over. A search on a child that loads again may fail as Unavailable, and nothing else may fail.
internal sealed class MovingReader(MovingEntities moving, EngineDatabase node, string name, bool isMaster, bool loadsAgain, Random random)
{
    private readonly ILatticeSet _set = node.Set(EntityType);

    // The newest version of each entity that this reader has met on its node.
    private readonly int[] _met = new int[MovingEntities.Most + 1];

    private volatile MovingQuestion? _question;

    public string Name => name;

    public int Answers { get; private set; }

    // The entities that had to come and came, in a search by one of their members that move or that they keep.
    public long Promised { get; private set; }

    public int CutOff { get; private set; }

    public string At => $"{name} asks for {_question?.ToString() ?? "its first search"}";

    public void Read()
    {
        var question = MovingQuestion.Next(random, moving);
        _question = question;

        try
        {
            var oldest = Oldest();
            var answer = question.Options is null ? Steps(question, oldest) : Whole(question, oldest);
            Judge(question, oldest, answer);
            Answers++;
        }
        catch (LatticeException refusal) when (loadsAgain && refusal.Error == LatticeErrorEnum.Unavailable)
        {
            CutOff++;
        }
    }

    private int[] Oldest()
    {
        if (isMaster)
        {
            return moving.AllDone();
        }

        for (var id = 1L; id <= MovingEntities.Most; id++)
        {
            if (_set.Get(id) is { } record)
            {
                Meet(id, record.Get<int>("Version"), "a read by its key");
            }
            else
            {
                Assert.True(id > Steady, $"{name}: no read by its key finds the entity {id}, which is never deleted.");
            }
        }

        return [.. _met];
    }

    private (List<MovingEntity> Items, bool HasMore) Whole(MovingQuestion question, int[] oldest)
    {
        var index = _set.Index(question.Index.Index.Name);
        var answer = index.Find(question.Search.Key(random), question.Options!, ConditionsOf(question));

        return ([.. answer.Items.Select(record => Taken(question, record, oldest))], answer.HasMore);
    }

    // What had completed on the master before a step began is the least that this step returns.
    private (List<MovingEntity> Items, bool HasMore) Steps(MovingQuestion question, int[] oldest)
    {
        var items = new List<MovingEntity>();
        using var steps = _set.Index(question.Index.Index.Name).Find(question.Search.Key(random), ConditionsOf(question)).GetEnumerator();
        var pauses = random.Next(4) == 0;

        while (true)
        {
            var least = isMaster ? moving.AllDone() : oldest;

            if (!steps.MoveNext())
            {
                return (items, false);
            }

            items.Add(Taken(question, steps.Current, least));

            if (pauses && random.Next(20) == 0)
            {
                Thread.Sleep(1);
            }
        }
    }

    private LatticeIndexCondition<LatticeRecord>[] ConditionsOf(MovingQuestion question) =>
        [.. question.Conditions.Select(condition => _set.Index(condition.Index.Index.Name).Condition(condition.Search.Key(random)))];

    // The state the record has, which is the whole of one that a write has begun, and no older than it may be.
    private MovingEntity Taken(MovingQuestion question, LatticeRecord record, int[] least)
    {
        var id = record.Get<long>("Id");
        var version = record.Get<int>("Version");
        Assert.True(version >= least[id], $"{Describe(question)} returned {id} in its version {version}, and {least[id]} was there before.");
        Assert.True(version <= moving.Begun(id), $"{Describe(question)} returned {id} in its version {version}, which no write has begun.");
        var state = moving.StateOf(id, version);
        Assert.True(state is not null && state.IsRecord(record), $"{Describe(question)} returned {id} with values that its version {version} does not have.");

        if (!isMaster)
        {
            Meet(id, version, question.ToString());
        }

        return state;
    }

    private void Meet(long id, int version, string where)
    {
        Assert.True(version >= _met[id], $"{name}: {where} returned {id} in its version {version}, after one of this reader had met {_met[id]}.");
        _met[id] = version;
    }

    private void Judge(MovingQuestion question, int[] oldest, (List<MovingEntity> Items, bool HasMore) answer)
    {
        var (items, hasMore) = answer;
        var offset = question.Options?.Offset ?? 0;
        var limit = question.Options?.Limit;
        var returned = new HashSet<long>();
        object?[]? place = null;

        foreach (var item in items)
        {
            Assert.True(returned.Add(item.Id), $"{Describe(question)} returned {item.Id} twice, the second time in its version {item.Version}.");
            var matches = question.MatchesOf(item);
            Assert.True(matches.Count > 0, $"{Describe(question)} returned {item.Id} in its version {item.Version}, which does not match.");
            var further = place is null ? matches[0] : matches.FirstOrDefault(key => question.Compare(key, place) >= 0);
            Assert.True(further is not null, $"{Describe(question)} returned {item.Id} in its version {item.Version} after ({string.Join(", ", place ?? [])}), and it has no match from there on.");
            place = further;
        }

        Assert.True(limit is null || items.Count <= limit, $"{Describe(question)} returned {items.Count} entities.");
        Assert.True(!hasMore || items.Count == limit, $"{Describe(question)} says that there are more, after {items.Count} entities.");

        // Every state the entities can have had while the search ran.
        var passed = new List<long>();
        var possible = 0;
        var promised = 0;

        for (var id = 1L; id <= MovingEntities.Most; id++)
        {
            var (canCome, kept) = Meanwhile(question, id, oldest[id], moving.Begun(id));
            possible += canCome ? 1 : 0;

            if (kept is null)
            {
                continue;
            }

            promised++;

            // It comes at a member that it keeps, or before it. Where the search ended early, it came as far as its last item.
            if (!returned.Contains(id) && (!hasMore || (place is not null && question.Compare(kept, place) < 0)))
            {
                passed.Add(id);
            }
        }

        Assert.True(passed.Count <= offset, $"{Describe(question)} did not return {string.Join(", ", passed)}, which keep a match all the time: more than it was to skip. It returned {items.Count}, and says there are {(hasMore ? "more" : "no more")}.");
        Assert.True(items.Count == 0 || possible >= offset + items.Count + (hasMore ? 1 : 0), $"{Describe(question)} returned {items.Count} entities and says there are {(hasMore ? "more" : "no more")}, where at most {possible} had a match.");
        Promised += promised;
    }

    // Whether the entity had a match in any version from the one to the other, and the first key that matched in all of them.
    private (bool CanCome, object?[]? Kept) Meanwhile(MovingQuestion question, long id, int from, int to)
    {
        // Too many to go through: it may have come, and nothing is promised.
        if (to - from > 200)
        {
            return (true, null);
        }

        var canCome = false;
        List<object?[]>? kept = null;

        for (var version = from; version <= to; version++)
        {
            var matches = question.MatchesOf(moving.StateOf(id, version));
            canCome |= matches.Count > 0;
            kept = kept is null ? [.. matches] : [.. kept.Where(key => matches.Any(other => question.Compare(key, other) == 0))];
        }

        return (canCome, kept!.FirstOrDefault());
    }

    private string Describe(MovingQuestion question) => $"{name}, at {node.Position}: {question}";
}
