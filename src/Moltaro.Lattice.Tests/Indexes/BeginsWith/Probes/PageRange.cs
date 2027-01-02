namespace Moltaro.Lattice.Tests.Indexes.BeginsWith.Probes;

// A range of a question about pages; an end that is null is open.
internal sealed record PageRange(object? From, bool IncludesFrom, object? To, bool IncludesTo);
