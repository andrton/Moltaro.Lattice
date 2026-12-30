namespace Moltaro.Lattice.Tests.Indexes.SeveralIndexes;

// What a search asks of one index of Order, and the same said of an order of the test, by which the expected answer is
// made.
internal sealed record Clause(string Index, IndexKey Key, Func<Order, bool> Matches);
