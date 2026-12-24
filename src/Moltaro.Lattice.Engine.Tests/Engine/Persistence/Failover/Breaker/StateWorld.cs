using System.Collections.Immutable;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Positions;
using Moltaro.Lattice.TestSupport.Versions;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.FailoverNodes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.Breaker;

// Copies of one database, their masters and children, and a few entities that all of them change. Beside each copy the
// world keeps which state every entity had after each commit, by the writes alone. That says whether a write that expects
// a state, read at any time on any node, has to succeed; the revisions and versions are only what is sent.
internal sealed class StateWorld(Random random) : IAsyncDisposable
{
    private const int MostStores = 4;

    private const int MostChildren = 3;

    // Few entities, so that masters of two copies often change the same one by commits of the same number.
    private const int Keys = 3;

    private const int StatesTriedAtACheck = 12;

    // The random halves of leaderships that a mark could treat apart, each given to one master. The others are random.
    private readonly Queue<uint> _nonces = new([0, uint.MaxValue, 0x8000_0000, 0x1_0000, 0xFFFF_0000, 0x7FFF_FFFF]);

    private readonly List<Store> _stores = [];

    private readonly List<Child> _children = [];

    private readonly List<Submitted> _submitted = [];

    // Every state any master made, by the revision it was read with first.
    private readonly Dictionary<LatticeRevision, State> _states = [];

    private int _names;

    // What the run met: writes that succeeded on the state they expected, and those that were refused; of these, the ones
    // that expected another state of the entity made by the commit of the same number; and what the opens read.
    public int Succeeded { get; private set; }

    public int Conflicted { get; private set; }

    public int ToldApartByTheLeadershipAlone { get; private set; }

    public int Repeated { get; private set; }

    public int FromTheJournalAlone { get; private set; }

    public int FromTheBaseAlone { get; private set; }

    public int FromBoth { get; private set; }

    private static LatticeSchema Schema { get; } = LatticeSchema.Compile("""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Numbered", "Version": "Version",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Name", "Type": "String" },
                { "Id": 3, "Name": "Version", "Type": "Int64" },
                { "Id": 4, "Name": "Tags", "Type": "Set", "Element": { "Type": "String" } }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByName", "Fields": [2] } ]
            },
            {
              "Id": 2, "Name": "Stamped", "Version": "Version",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Name", "Type": "String" },
                { "Id": 3, "Name": "Version", "Type": "String", "Nullable": true },
                { "Id": 4, "Name": "Tags", "Type": "Set", "Element": { "Type": "String" } }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByName", "Fields": [2] } ]
            }
          ]
        }
        """);

    public async Task StartAsync()
    {
        var store = new Store(new ControlledProvider(), [ImmutableDictionary<(string, long), State>.Empty], []);
        _stores.Add(store);
        await OpenAsync(store);
        await WriteAsync(store);

        // Every run opens a store from its journal alone, and one from its base alone.
        await CopyAsync(store);
        await OpenAsync(_stores[^1]);
        await store.Master!.CheckpointAsync();
        await CloseAsync(store);
        await OpenAsync(store);
    }

    public async Task StepAsync()
    {
        var open = _stores.Where(store => store.Master is not null).ToList();
        var closed = _stores.Where(store => store.Master is null).ToList();
        switch (random.Next(14))
        {
            case 0 or 1 when closed.Count > 0:
                await OpenAsync(Any(closed));
                break;
            case 2 when open.Count > 0:
                await CloseAsync(Any(open));
                break;
            case 3 or 4 when _stores.Where(store => store.Provider.OpenCalls > 0).ToList() is { Count: > 0 } opened:
                await CopyAsync(Any(opened));
                break;
            case 5 when open.Count > 0:
                await ConnectAsync(Any(open));
                break;
            case 6 or 7 when open.Count > 0:
                await RepeatAsync(Any(open));
                break;
            case 8 when open.Count > 0:
                await CheckpointAsync(Any(open));
                break;
            default:
                if (open.Count > 0)
                {
                    await WriteAsync(Any(open));
                }

                break;
        }
    }

    // Compares what every node holds with the writes, then tries states of any time on the nodes that take writes.
    public async Task CheckAsync()
    {
        foreach (var child in _children)
        {
            if (child.Kept is null)
            {
                await child.Node.WaitForPositionAsync(child.Source.Master!.Position).AsTask().WaitAsync(Bound);
            }

            ExpectContents(child.Node, child.Kept ?? child.Source.Contents);
        }

        foreach (var store in _stores.Where(store => store.Master is not null))
        {
            ExpectContents(store.Master!, store.Contents);
            var sharing = _states.Values.Where(state => store.Contents.TryGetValue((state.Type, state.Token.Id), out var current) &&
                current != state && SequenceOf(current) == SequenceOf(state)).ToList();
            foreach (var state in sharing.Concat(Enumerable.Range(0, StatesTriedAtACheck).Select(_ => Any([.. _states.Values]))))
            {
                await ExpectAsync(store, state);
            }

            ExpectContents(store.Master!, store.Contents);
        }
    }

    // Tries every state ever made on a master of every copy, in a random order.
    public async Task FinishAsync()
    {
        foreach (var store in _stores)
        {
            if (store.Master is null)
            {
                await OpenAsync(store);
            }

            var states = _states.Values.ToArray();
            random.Shuffle(states);
            foreach (var state in states)
            {
                await ExpectAsync(store, state);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var child in _children)
        {
            await child.Node.DisposeAsync();
        }

        foreach (var store in _stores.Where(store => store.Master is not null))
        {
            await store.Master!.DisposeAsync();
        }
    }

    // Every way a node gives a state of an entity gives the revision and the version its master first gave.
    private static void ExpectContents(EngineDatabase node, ImmutableDictionary<(string Type, long Id), State> contents)
    {
        foreach (var type in new[] { VersionedTypes.Numbered, VersionedTypes.Stamped })
        {
            var set = node.Set(type);
            Assert.Equal(
                contents.Values.Where(state => state.Type == type).Select(state => (state.Token.Id, state.Name, state.Token.Version)).Order(),
                set.Enumerate().Select(record => ((long)record["Id"]!, (string)record["Name"]!, record["Version"])).Order());
        }

        foreach (var state in contents.Values)
        {
            var set = node.Set(state.Type);
            Assert.Equal(state.Token, VersionedTypes.Read(node, state.Type, state.Token.Id));
            Assert.Equal(state.Token.Version, Assert.Single(set.Index("ByName").Find(IndexKey.Equal(state.Name)))["Version"]);
            Assert.True(set.TryView(state.Token.Id, static view => new Viewed(view.Revision, view["Name"].GetString()), out var viewed));
            Assert.Equal(new Viewed(state.Token.Revision, state.Name), viewed);
        }
    }

    // A write in a form of its own that expects the state, on the master or through a child.
    private Task ExpectAsync(Store store, State state)
    {
        var member = Expecting(state);

        return SubmitAsync(store, random.Next(3) == 0
            ? new Submitted([new Member(KindEnum.DeleteByKey, state.Type, Keys + 1, null, null), member], InABatch: true)
            : new Submitted([member], InABatch: random.Next(4) == 0));
    }

    private Member Expecting(State state) =>
        new(Any([KindEnum.Replace, KindEnum.Delete, KindEnum.UpdateOnRevision]), state.Type, state.Token.Id, $"name {++_names}", state);

    private async Task OpenAsync(Store store)
    {
        var head = store.Provider.Head;
        store.Master = await OpenMasterAsync(store.Provider, _nonces.TryDequeue(out var nonce) ? nonce : (uint)random.NextInt64(1L << 32), Schema);
        if (head.Sequence > 0)
        {
            FromTheJournalAlone += head.BaseSequence == 0 ? 1 : 0;
            FromTheBaseAlone += head.BaseSequence == head.Sequence ? 1 : 0;
            FromBoth += head.BaseSequence > 0 && head.BaseSequence < head.Sequence ? 1 : 0;
        }

        ExpectContents(store.Master, store.Contents);
    }

    // A kill, or a close that saves what the base is missing.
    private async Task CloseAsync(Store store)
    {
        if (random.Next(2) == 0)
        {
            await store.Master!.CheckpointAsync();
        }

        await store.Master!.DisposeAsync();
        store.Master = null;
        foreach (var child in _children.Where(child => child.Source == store && child.Kept is null))
        {
            await Eventually.HoldsAsync(() => child.Node.GetLocalStatus().Connection == LatticeConnectionStateEnum.Disconnected,
                "A child did not notice that its master closed.");
            child.Kept = store.After[(int)PositionSequence.Of(child.Node.Position)];
        }
    }

    // A standby, a backup, or the store another master goes on with while the one of the original still runs. The original
    // is not dropped, since its master may be held in a checkpoint.
    private async Task CopyAsync(Store store)
    {
        var copy = new Store(store.Provider.Copy(), [.. store.After], new(store.Outcomes));
        _stores.Add(copy);
        if (_stores.Count > MostStores)
        {
            var dropped = Any([.. _stores.Where(other => other != store && other != copy)]);
            if (dropped.Master is not null)
            {
                await CloseAsync(dropped);
            }

            _stores.Remove(dropped);
        }
    }

    // A checkpoint, sometimes with writes while it saves the roots, so that rows of the base are newer than its position,
    // and sometimes with a copy taken after the roots were saved and before the position moved.
    private async Task CheckpointAsync(Store store)
    {
        var interrupted = random.Next(3) > 0;
        var copied = false;
        store.Provider.Saving = async (_, _) =>
        {
            if (interrupted)
            {
                interrupted = false;
                await WriteAsync(store);
            }
        };
        store.Provider.Moving = async _ =>
        {
            if (!copied && random.Next(2) == 0)
            {
                copied = true;
                await WriteAsync(store);
                await CopyAsync(store);
            }
        };

        await store.Master!.CheckpointAsync();
        store.Provider.Saving = null;
        store.Provider.Moving = null;
    }

    private async Task ConnectAsync(Store store)
    {
        if (_children.Count == MostChildren)
        {
            var left = Any(_children);
            _children.Remove(left);
            await left.Node.DisposeAsync();
        }

        _children.Add(new Child(await OpenChildAsync(store.Master!), store));
    }

    private async Task WriteAsync(Store store)
    {
        for (var count = random.Next(1, 4); count > 0; count--)
        {
            var keys = new[] { VersionedTypes.Numbered, VersionedTypes.Stamped }
                .SelectMany(type => Enumerable.Range(1, Keys).Select(id => (Type: type, Id: (long)id))).ToArray();
            random.Shuffle(keys);
            var inABatch = random.Next(2) == 0;
            var members = keys.Take(inABatch ? random.Next(1, 5) : 1).Select(key => AnyMember(store, key.Type, key.Id)).ToArray();
            await SubmitAsync(store, new Submitted(members, inABatch));
        }
    }

    // A change of the entity that succeeds in the copy, or now and then one that expects a state it has not.
    private Member AnyMember(Store store, string type, long id)
    {
        var name = $"name {++_names}";
        if (random.Next(20) == 0 && _states.Values.Where(state => state.Type == type && state.Token.Id == id).ToList() is { Count: > 0 } states)
        {
            return Expecting(Any(states));
        }

        if (!store.Contents.TryGetValue((type, id), out var current))
        {
            return new Member(Any([KindEnum.Insert, KindEnum.Insert, KindEnum.Upsert, KindEnum.DeleteByKey]), type, id, name, null);
        }

        return random.Next(8) switch
        {
            0 => new Member(KindEnum.Upsert, type, id, name, null),
            1 => new Member(KindEnum.DeleteByKey, type, id, null, null),
            2 or 3 => new Member(KindEnum.Update, type, id, name, null),
            4 => new Member(KindEnum.UnchangedUpdate, type, id, null, null),
            _ => Expecting(current),
        };
    }

    // A write of any time under its operation id. A copy that holds it answers with what it did there; one that a failover
    // left without it executes it on what the entities are there now.
    private Task RepeatAsync(Store store)
    {
        Repeated++;

        return SubmitAsync(store, Any(_submitted));
    }

    private async Task SubmitAsync(Store store, Submitted write)
    {
        var node = Any([store.Master!, .. _children.Where(child => child.Source == store && child.Kept is null).Select(child => child.Node)]);
        if (node != store.Master)
        {
            await node.WaitForPositionAsync(store.Master!.Position).AsTask().WaitAsync(Bound);
        }

        var held = write.Id is { } id ? store.Outcomes.GetValueOrDefault(id) : null;
        var expected = held ?? Decide(store.Contents, write.Members, write.InABatch);
        LatticeWriteResult result;
        object?[] versions;
        try
        {
            (result, versions) = await SendAsync(node, write);
        }
        catch (LatticeException refusal) when (refusal.OperationId is not null)
        {
            Assert.True(expected.Refusal == refusal.Error, $"{Describe(write)} was refused with {refusal.Error} on {Describe(store.Contents)}, where {expected.Refusal?.ToString() ?? "success"} is due.");
            Assert.Equal(expected.Failing, refusal.OperationIndex);
            Remember(store, write, refusal.OperationId.Value, expected);
            if (held is null && refusal.Error == LatticeErrorEnum.RevisionConflict)
            {
                CountConflict(store, write.Members[expected.Failing ?? 0]);
            }

            return;
        }

        Assert.True(expected.Refusal is null, $"{Describe(write)} succeeded on {Describe(store.Contents)}, where {expected.Refusal} is due.");
        if (held is null)
        {
            Assert.Equal((ulong)store.After.Count, PositionSequence.Of(result.Position));
            expected = expected with { Made = Take(store, write.Members, expected.Changes) };
            Succeeded += write.Members.Count(member => member.Expected is not null);
        }

        for (var place = 0; place < write.Members.Length; place++)
        {
            if (write.Members[place].Kind is KindEnum.Insert or KindEnum.Upsert or KindEnum.Replace)
            {
                Assert.Equal(expected.Made[place]!.Token.Version, versions[place]);
            }
        }

        Remember(store, write, result.OperationId, expected);
    }

    private void Remember(Store store, Submitted write, LatticeOperationId id, Outcome outcome)
    {
        if (write.Id is null)
        {
            _submitted.Add(write with { Id = id });
        }

        store.Outcomes[id] = outcome;
    }

    private void CountConflict(Store store, Member member)
    {
        Conflicted++;
        if (store.Contents.TryGetValue((member.Type, member.Id), out var current) && SequenceOf(current) == SequenceOf(member.Expected!))
        {
            ToldApartByTheLeadershipAlone++;
        }
    }

    // The sequence of the write that made the state, the low half of a revision.
    private static string SequenceOf(State state) => state.Token.Revision.ToString()[16..];

    // What the write does to the contents, by the rules of the contract and by which state an entity has, never by a token.
    private static Outcome Decide(ImmutableDictionary<(string, long), State> contents, Member[] members, bool inABatch)
    {
        var changes = new bool[members.Length];
        for (var place = 0; place < members.Length; place++)
        {
            var member = members[place];
            var current = contents.GetValueOrDefault((member.Type, member.Id));
            LatticeErrorEnum? refusal = member.Kind switch
            {
                KindEnum.Insert when current is not null => LatticeErrorEnum.DuplicateKey,
                KindEnum.Update or KindEnum.UnchangedUpdate when current is null => LatticeErrorEnum.NotFound,
                KindEnum.Replace or KindEnum.Delete or KindEnum.UpdateOnRevision when current is null || current != member.Expected => LatticeErrorEnum.RevisionConflict,
                _ => null,
            };
            if (refusal is not null)
            {
                return new Outcome(refusal, inABatch ? place : null, [], []);
            }

            changes[place] = member.Kind switch
            {
                KindEnum.DeleteByKey => current is not null,
                KindEnum.UnchangedUpdate => false,
                _ => true,
            };
        }

        return new Outcome(null, null, changes, []);
    }

    // The states the write made, as the master gives them now, each with a token no other state of any copy had.
    private State?[] Take(Store store, Member[] members, bool[] changes)
    {
        var contents = store.Contents;
        var made = new State?[members.Length];
        for (var place = 0; place < members.Length; place++)
        {
            var member = members[place];
            var key = (member.Type, member.Id);
            if (!changes[place])
            {
                continue;
            }

            if (member.Kind is KindEnum.Delete or KindEnum.DeleteByKey)
            {
                contents = contents.Remove(key);
                continue;
            }

            var token = VersionedTypes.Read(store.Master!, member.Type, member.Id);
            var state = made[place] = new State(member.Type, member.Name!, token);
            Assert.True(_states.TryAdd(token.Revision, state), $"Two states have the revision {token.Revision}.");
            Assert.DoesNotContain(_states.Values, other => other != state && Equals(other.Token.Version, token.Version));
            contents = contents.SetItem(key, state);
        }

        store.After.Add(contents);

        return made;
    }

    private static async Task<(LatticeWriteResult Result, object?[] Versions)> SendAsync(EngineDatabase node, Submitted write)
    {
        var records = write.Members.Select(member => RecordOf(node, member)).ToArray();
        var result = write.InABatch ? await SendBatchAsync(node, write, records) : await SendSingleAsync(node, write.Members[0], records[0], write.Id);

        return (result, [.. records.Select(record => record["Version"])]);
    }

    private static LatticeRecord RecordOf(EngineDatabase node, Member member)
    {
        var record = VersionedTypes.Of(node, member.Type, member.Id, member.Name ?? "");
        record["Tags"] = new HashSet<string>();
        if (member.Expected is { } expected)
        {
            record["Version"] = expected.Token.Version;
        }

        return record;
    }

    private static async Task<LatticeWriteResult> SendBatchAsync(EngineDatabase node, Submitted write, LatticeRecord[] records)
    {
        using var batch = node.CreateWriteBatch();
        for (var place = 0; place < records.Length; place++)
        {
            var member = write.Members[place];
            switch (member.Kind)
            {
                case KindEnum.Insert:
                    batch.Insert(records[place]);
                    break;
                case KindEnum.Upsert:
                    batch.Upsert(records[place]);
                    break;
                case KindEnum.Replace:
                    batch.Replace(records[place]);
                    break;
                case KindEnum.Delete:
                    batch.Delete(records[place]);
                    break;
                case KindEnum.DeleteByKey:
                    batch.Delete(member.Type, member.Id);
                    break;
                case KindEnum.Update or KindEnum.UnchangedUpdate:
                    batch.Update(UpdateOf(node, member));
                    break;
                default:
                    batch.Update(UpdateOf(node, member), RevisionOf(member));
                    break;
            }
        }

        return write.Id is { } id ? await batch.CommitAsync(id) : await batch.CommitAsync();
    }

    private static async Task<LatticeWriteResult> SendSingleAsync(EngineDatabase node, Member member, LatticeRecord record, LatticeOperationId? repeatOf)
    {
        var set = node.Set(member.Type);
        if (repeatOf is { } id)
        {
            return await (member.Kind switch
            {
                KindEnum.Insert => set.InsertAsync(record, id),
                KindEnum.Upsert => set.UpsertAsync(record, id),
                KindEnum.Replace => set.ReplaceAsync(record, id),
                KindEnum.Delete => set.DeleteAsync(record, id),
                KindEnum.DeleteByKey => set.DeleteAsync(member.Id, id),
                KindEnum.Update or KindEnum.UnchangedUpdate => UpdateOf(node, member).CommitAsync(id),
                _ => UpdateOf(node, member).CommitAsync(RevisionOf(member), id),
            });
        }

        return await (member.Kind switch
        {
            KindEnum.Insert => set.InsertAsync(record),
            KindEnum.Upsert => set.UpsertAsync(record),
            KindEnum.Replace => set.ReplaceAsync(record),
            KindEnum.Delete => set.DeleteAsync(record),
            KindEnum.DeleteByKey => set.DeleteAsync(member.Id),
            KindEnum.Update or KindEnum.UnchangedUpdate => UpdateOf(node, member).CommitAsync(),
            _ => UpdateOf(node, member).CommitAsync(RevisionOf(member)),
        });
    }

    private static LatticeUpdate UpdateOf(EngineDatabase node, Member member)
    {
        var update = node.Set(member.Type).CreateUpdate(member.Id);
        if (member.Kind == KindEnum.UnchangedUpdate)
        {
            update.SetRemove("Tags", "absent");
        }
        else
        {
            update.Assign("Name", member.Name!);
        }

        return update;
    }

    // The revision read with the state, or for a String version the one its text holds.
    private static LatticeRevision RevisionOf(Member member) =>
        member.Expected!.Token.Version is string text ? LatticeRevision.Parse(text) : member.Expected.Token.Revision;

    private static string Describe(Submitted write) =>
        string.Join(", ", write.Members.Select(member => $"{member.Kind} {member.Type} {member.Id} expecting {member.Expected?.Token.Revision.ToString() ?? "nothing"}"));

    private static string Describe(ImmutableDictionary<(string, long), State> contents) =>
        string.Join(", ", contents.Values.Select(state => $"{state.Type} {state.Token.Id} at {state.Token.Revision}"));

    private T Any<T>(IReadOnlyList<T> from) => from[random.Next(from.Count)];

    // What a member does. Replace, Delete and UpdateOnRevision expect a state.
    private enum KindEnum
    {
        Insert,
        Upsert,
        Replace,
        Delete,
        DeleteByKey,
        Update,
        UnchangedUpdate,
        UpdateOnRevision,
    }

    // A state of an entity, told from every other one by its instance.
    private sealed class State(string type, string name, KeptState token)
    {
        public string Type { get; } = type;

        public string Name { get; } = name;

        public KeptState Token { get; } = token;
    }

    private sealed record Viewed(LatticeRevision Revision, string? Name);

    private sealed record Member(KindEnum Kind, string Type, long Id, string? Name, State? Expected);

    // A write as it was sent, with its operation id once it has one.
    private sealed record Submitted(Member[] Members, bool InABatch)
    {
        public LatticeOperationId? Id { get; init; }
    }

    // What a write did in one copy: its refusal and the place of the member refused, or which members changed something and
    // the states they made.
    private sealed record Outcome(LatticeErrorEnum? Refusal, int? Failing, bool[] Changes, State?[] Made);

    // A copy of the database, the states of its entities after each commit, what it answers to a repeat, and its master
    // while one leads it.
    private sealed class Store(ControlledProvider provider, List<ImmutableDictionary<(string Type, long Id), State>> after, Dictionary<LatticeOperationId, Outcome> outcomes)
    {
        public ControlledProvider Provider { get; } = provider;

        public List<ImmutableDictionary<(string Type, long Id), State>> After { get; } = after;

        public ImmutableDictionary<(string Type, long Id), State> Contents => After[^1];

        public Dictionary<LatticeOperationId, Outcome> Outcomes { get; } = outcomes;

        public EngineDatabase? Master { get; set; }
    }

    // A child of the master of a store; the states it kept once it has lost that master.
    private sealed class Child(EngineDatabase node, Store source)
    {
        public EngineDatabase Node { get; } = node;

        public Store Source { get; } = source;

        public ImmutableDictionary<(string Type, long Id), State>? Kept { get; set; }
    }
}
