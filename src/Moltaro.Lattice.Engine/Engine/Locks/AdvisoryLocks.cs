using Moltaro.Lattice.Access.Values;

namespace Moltaro.Lattice.Engine.Locks;

internal sealed class AdvisoryLocks : ILatticeLocks
{
    public ValueTask<ILatticeLockHandle> AcquireSharedAsync(
        string name, CancellationToken cancellationToken = default) =>
        throw Unsupported(name);

    public ValueTask<ILatticeLockHandle> AcquireSharedAsync(
        string name, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        throw Unsupported(name, timeout);

    public ValueTask<ILatticeLockHandle> AcquireExclusiveAsync(
        string name, CancellationToken cancellationToken = default) =>
        throw Unsupported(name);

    public ValueTask<ILatticeLockHandle> AcquireExclusiveAsync(
        string name, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        throw Unsupported(name, timeout);

    public ValueTask<ILatticeLockHandle?> TryAcquireSharedAsync(
        string name, CancellationToken cancellationToken = default) =>
        throw Unsupported(name);

    public ValueTask<ILatticeLockHandle?> TryAcquireSharedAsync(
        string name, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        throw Unsupported(name, timeout);

    public ValueTask<ILatticeLockHandle?> TryAcquireExclusiveAsync(
        string name, CancellationToken cancellationToken = default) =>
        throw Unsupported(name);

    public ValueTask<ILatticeLockHandle?> TryAcquireExclusiveAsync(
        string name, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        throw Unsupported(name, timeout);

    private static NotSupportedException Unsupported(string name, TimeSpan timeout = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!WellFormedText.IsWellFormed(name))
        {
            throw new ArgumentException("The lock name must be well-formed Unicode.", nameof(name));
        }

        if (timeout != TimeSpan.Zero && !LatticeDatabaseOptions.IsFiniteTimeout(timeout))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "The contention timeout must be between zero and one day.");
        }

        return new NotSupportedException("Advisory locks are not implemented yet.");
    }
}
