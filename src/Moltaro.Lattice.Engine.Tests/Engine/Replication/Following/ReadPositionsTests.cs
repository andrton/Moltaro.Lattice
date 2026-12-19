using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Following;

// A read on a child answers with a state the master had at some position from the position of the child before
// the read to the one after it (principle 7 of AGENTS.md). A bounded soak: the master inserts and deletes one
// key again and again, readers on the child read it all the while, each between two reads of the position,
// and every answer is compared with what the master held between the two. Each reader has a thread of its
// own (OwnThread), which its synchronous reads never give back.
public sealed class ReadPositionsTests
{
    private const int Pairs = 5_000;

    private const int Readers = 4;

    private const long Key = 1;

    [Fact]
    public async Task Read_on_a_child_never_returns_a_state_at_a_position_at_which_the_master_did_not_have_it()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        var pieces = master.Set<PieceSchema.Piece>();

        // The positions of the writes of the master in their order, from the readiness of the child on, and
        // whether the master held the key from each of them on.
        var sequences = new List<ulong> { child.Position.Sequence };
        var held = new List<bool> { false };
        using var stop = new CancellationTokenSource();
        var firstReads = Enumerable.Range(0, Readers).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var readers = Enumerable.Range(0, Readers).Select(reader => OwnThread.Run(() => Read(child, firstReads[reader], stop.Token))).ToArray();

        // Every reader has read once before the first write, however late its thread starts; a reader that
        // failed its first read has ended, and the test reports it below.
        await Task.WhenAll(readers.Select((reader, index) => Task.WhenAny(reader, firstReads[index].Task))).WaitAsync(Bound);

        for (var pair = 0; pair < Pairs; pair++)
        {
            var inserted = await pieces.InsertAsync(PieceSchema.Of(Key, name: 8));

            sequences.Add(inserted.Position.Sequence);
            held.Add(true);

            var deleted = await pieces.DeleteAsync(Key);

            sequences.Add(deleted.Position.Sequence);
            held.Add(false);
        }

        await Eventually.AtAsync(child, master.Position);
        await stop.CancelAsync();

        var answers = (await Task.WhenAll(readers).WaitAsync(Bound)).SelectMany(read => read).ToList();
        var wrong = answers.Where(answer => !MasterHad(sequences, held, answer)).ToList();

        Assert.NotEmpty(answers);
        Assert.True(
            wrong.Count == 0,
            $"{wrong.Count} of {answers.Count} distinct answers on the child gave a state the master did not have between their positions, the first {(wrong.FirstOrDefault().Found ? "found" : "missed")} the key between {wrong.FirstOrDefault().From} and {wrong.FirstOrDefault().To}.");
    }

    // Reads the key between two reads of the position of the child until the token ends the reads, and
    // signals its first read; returns every answer, an answer the same as the one before it once.
    private static List<(bool Found, ulong From, ulong To)> Read(ILatticeDatabase child, TaskCompletionSource firstRead, CancellationToken stop)
    {
        var pieces = child.Set<PieceSchema.Piece>();
        var answers = new List<(bool Found, ulong From, ulong To)>();

        while (!stop.IsCancellationRequested)
        {
            var from = child.Position.Sequence;
            var found = pieces.Get(Key) is not null;
            var to = child.Position.Sequence;
            (bool Found, ulong From, ulong To) answer = (found, from, to);

            if (answers.Count == 0 || answers[^1] != answer)
            {
                answers.Add(answer);
            }

            firstRead.TrySetResult();
        }

        return answers;
    }

    // Whether the master held the key as the answer says at some position from its first to its last, both
    // included: from the last write at or before the first position to the last write at or before the last.
    private static bool MasterHad(List<ulong> sequences, List<bool> held, (bool Found, ulong From, ulong To) answer)
    {
        var place = sequences.BinarySearch(answer.From);

        if (place < 0)
        {
            place = ~place - 1;
        }

        for (; place < sequences.Count && sequences[place] <= answer.To; place++)
        {
            if (held[place] == answer.Found)
            {
                return true;
            }
        }

        return false;
    }
}
