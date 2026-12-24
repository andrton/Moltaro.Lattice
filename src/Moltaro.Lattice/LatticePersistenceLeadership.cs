namespace Moltaro.Lattice;

/// <summary>
/// One leadership of a store that wrote something: an entry of
/// <see cref="LatticePersistenceHead.Leaderships"/>. It wrote what follows its start, up to the
/// start of the next entry.
/// </summary>
/// <param name="Number">
/// The number the open took, above zero. Its high 32 bits advance at each open, from 1 in a new
/// store. Its low 32 bits are the <c>leadershipNonce</c> the engine gave to
/// <see cref="ILatticePersistenceProvider.OpenAsync"/>.
/// </param>
/// <param name="StartSequence">The last committed journal position when the leadership was taken.</param>
public readonly record struct LatticePersistenceLeadership(long Number, ulong StartSequence);
