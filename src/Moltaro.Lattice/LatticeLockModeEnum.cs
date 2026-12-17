namespace Moltaro.Lattice;

/// <summary>Which other callers can hold the same advisory lock at the same time.</summary>
public enum LatticeLockModeEnum
{
    /// <summary>Several shared holders may work together.</summary>
    Shared = 0,

    /// <summary>Only this holder may hold the name.</summary>
    Exclusive = 1,
}
