namespace Moltaro.Lattice.TestSupport.Persistence;

// The check of the stored catalog that a test gives a provider it opens itself
// (ILatticePersistenceProvider.OpenAsync): it accepts every catalog, as a test that is not about the check
// needs.
internal static class AnyCatalog
{
    public static readonly Action<ReadOnlyMemory<byte>> Accepted = static _ => { };
}
