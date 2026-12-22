using Moltaro.Lattice.Engine.Entities;

namespace Moltaro.Lattice.Engine.Tests.Engine.Enumeration;

// The rounds a pass may take: one for each step, one for each round that made room, and the rounds of WordsPerRound
// words of each table it walked (docs/design/arena-protocol.md, "An enumeration").
internal static class PassRoundBound
{
    // The bound adds up the ways a round ends, from these facts:
    // - a step takes a reading as it starts, one as it ends and one in each round (ReadRounds);
    // - a round ends with an entity, with the pass, for room or at WordsPerRound words (EntityTable.TryReadNext);
    // - room is made for the first key and for a key past three quarters of the places (ReturnedKeys.PlacesFor).
    // A growth starts a walk of the grown table (WalkedTables), and a room round reads its word again.
    public static void AssertHolds(int readings, int returned, IReadOnlyList<long> tables)
    {
        var steps = returned + 1;
        var rooms = RoomRoundsFor(returned);
        var bound = steps + rooms + tables.Sum(words => (int)((words + rooms) / EntityTable.WordsPerRound));
        var taken = readings - (2 * steps);

        Assert.True(taken <= bound,
            $"The pass took {taken} rounds: at most {bound} expected, {steps} steps, {rooms} rounds that made room, and the rounds " +
            $"of {EntityTable.WordsPerRound} words of the {tables.Count} tables it walked, of {string.Join(", ", tables)} words.");
    }

    // One before the first key, and one before each key that would take more than three quarters of the places.
    private static int RoomRoundsFor(int keys)
    {
        var rooms = 0;
        var places = 0L;

        for (var count = 1; count <= keys; count++)
        {
            var next = ReturnedKeys.PlacesFor(count, places);

            if (next != places)
            {
                rooms++;
                places = next;
            }
        }

        return rooms;
    }
}
