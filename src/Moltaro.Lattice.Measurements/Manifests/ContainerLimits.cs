namespace Moltaro.Lattice.Measurements.Manifests;

// The limits of a container of a node as docker run takes them: --cpus, --memory and --memory-swap, the
// last two in bytes. A swap limit equal to the memory limit leaves the container no swap.
internal sealed record ContainerLimits(double Cpus, long MemoryBytes, long MemorySwapBytes);
