using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming.Probes.RandomAbsences;

// One write of a random run (AbsenceRun): what it does when it runs, and every answer the callers of its ID got. Any node
// can repeat it, so the lock protects the answers.
internal sealed class RandomWrite(RandomWriteKindEnum kind, params (long Key, int? Count)[] effects)
{
    private const int DataLength = 20_000;

    private readonly Lock _lock = new();
    private readonly List<string> _answers = [];

    // By the name of the node.
    private readonly Dictionary<string, ulong> _positions = [];
    private ulong? _position;
    private bool _mayHaveRun;
    private bool _repeated;

    public RandomWriteKindEnum Kind => kind;

    // The keys it writes with the Count each gets, null for one it deletes.
    public IReadOnlyList<(long Key, int? Count)> Effects => effects;

    public LatticeOperationId Id { get; set; }

    // The position a caller was told so far, on any node, or null.
    public ulong? Position
    {
        get
        {
            lock (_lock)
            {
                return _position;
            }
        }
    }

    // The number of groups the store had been given when the first caller was told by the master that the outcome is
    // unknown; null when none was, or when the ID was used again.
    public int? GroupsWhenTold { get; private set; }

    // Every caller was told that nothing of its call was executed.
    public bool NeverRan
    {
        get
        {
            lock (_lock)
            {
                return _position is null && !_mayHaveRun;
            }
        }
    }

    // The position a caller on the node given was told so far, or null.
    public ulong? PositionToldOn(string node)
    {
        lock (_lock)
        {
            return _positions.TryGetValue(node, out var position) ? position : null;
        }
    }

    // A piece whose whole content follows from its key and its Count.
    public static PieceSchema.Piece Make(long key, int count)
    {
        var piece = PieceSchema.Of(key, 1 + (count % 7), data: count % 5 == 0 ? DataLength : count % 64);
        for (var index = 0; index < piece.Data!.Length; index++)
        {
            piece.Data[index] = (byte)((index * 31) + count);
        }

        piece.Count = count;
        return piece;
    }

    public static bool IsWhole(PieceSchema.Piece piece)
    {
        var made = Make(piece.Id, piece.Count);
        return piece.Name == made.Name && piece.Data is not null && piece.Data.AsSpan().SequenceEqual(made.Data);
    }

    public void Repeats()
    {
        lock (_lock)
        {
            _repeated = true;
            GroupsWhenTold = null;
        }
    }

    public void Succeeded(string node, LatticeWriteResult result)
    {
        lock (_lock)
        {
            _answers.Add($"position {result.Position.Sequence} on {node}");
            if (_position is { } earlier && earlier != result.Position.Sequence)
            {
                Assert.Fail($"One write was given two positions: {this}.");
            }

            _position = result.Position.Sequence;
            _positions[node] = result.Position.Sequence;
        }
    }

    // What a caller was told instead of a result, and the number of groups the store had been given by then.
    public void Failed(string node, string answer, bool mayHaveRun, int? groups)
    {
        lock (_lock)
        {
            _answers.Add($"{answer} on {node}");
            _mayHaveRun |= mayHaveRun;
            if (mayHaveRun && !_repeated)
            {
                GroupsWhenTold = groups;
            }
        }
    }

    // The call, under the ID given or a new one. The caller goes on with its own objects as soon as the call has ended.
    public async Task<LatticeWriteResult> CallAsync(EngineDatabase node, LatticeOperationId repeatOf, CancellationToken token)
    {
        var pieces = node.Set<PieceSchema.Piece>();
        var given = effects.Select(effect => effect.Count is { } count ? Make(effect.Key, count) : null).ToArray();
        using var batch = kind == RandomWriteKindEnum.Batch ? node.CreateWriteBatch() : null;
        try
        {
            switch (kind)
            {
                case RandomWriteKindEnum.Insert:
                    return await (repeatOf.IsValid ? pieces.InsertAsync(given[0]!, repeatOf, token) : pieces.InsertAsync(given[0]!, token));

                case RandomWriteKindEnum.Replace:
                    return await (repeatOf.IsValid ? pieces.ReplaceAsync(given[0]!, repeatOf, token) : pieces.ReplaceAsync(given[0]!, token));

                case RandomWriteKindEnum.Delete:
                    return await (repeatOf.IsValid ? pieces.DeleteAsync(effects[0].Key, repeatOf, token) : pieces.DeleteAsync(effects[0].Key, token));

                case RandomWriteKindEnum.Batch:
                    for (var place = 0; place < effects.Length; place++)
                    {
                        if (given[place] is { } piece)
                        {
                            batch!.Upsert(piece);
                        }
                        else
                        {
                            batch!.Delete("Piece", effects[place].Key);
                        }
                    }

                    return await (repeatOf.IsValid ? batch!.CommitAsync(repeatOf, token) : batch!.CommitAsync(token));

                default:
                    return await (repeatOf.IsValid ? pieces.UpsertAsync(given[0]!, repeatOf, token) : pieces.UpsertAsync(given[0]!, token));
            }
        }
        finally
        {
            foreach (var piece in given)
            {
                if (piece is not null)
                {
                    Array.Clear(piece.Data!);
                    piece.Count = -1;
                }
            }
        }
    }

    public override string ToString()
    {
        lock (_lock)
        {
            return $"{kind} of {string.Join(", ", effects)} under {Id}, told: {string.Join("; ", _answers)}";
        }
    }
}
