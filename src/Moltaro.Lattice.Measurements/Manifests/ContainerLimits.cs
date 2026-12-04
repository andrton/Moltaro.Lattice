namespace Moltaro.Lattice.Measurements.Manifests;

// The limits of a container of a node as docker run takes them: --cpus and --memory, the memory in bytes.
// The swap limit is not stated apart: it equals the memory limit, which leaves the container no swap.
internal sealed record ContainerLimits(double Cpus, long MemoryBytes)
{
    public long MemorySwapBytes => MemoryBytes;
}
