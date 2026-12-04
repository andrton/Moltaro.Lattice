namespace Moltaro.Lattice.Measurements.Footprint;

// The retained footprint of one side at one point of the memory gate, as one run measured it: what the
// side retains on the managed heap beyond the baseline of its process, the native bytes granted to it,
// for the managed reference none, and the components the total is attributed to. The total is the
// managed and the native bytes together, and the components add up to it exactly.
internal sealed class SideFootprint
{
    private SideFootprint(string side, FootprintPhaseEnum phase, long managedRetainedBytes, long nativeGrantedBytes,
        IReadOnlyList<FootprintComponent> components)
    {
        Side = side;
        Phase = phase;
        ManagedRetainedBytes = managedRetainedBytes;
        NativeGrantedBytes = nativeGrantedBytes;
        Components = components;
    }

    public string Side { get; }

    public FootprintPhaseEnum Phase { get; }

    public long ManagedRetainedBytes { get; }

    public long NativeGrantedBytes { get; }

    public long TotalBytes => ManagedRetainedBytes + NativeGrantedBytes;

    // One entry for every kind of FootprintComponentEnum, in the order of the kinds.
    public IReadOnlyList<FootprintComponent> Components { get; }

    // The footprint of the side measured with the totals given, attributed as given: every kind that the
    // attribution leaves out is zero, and OtherManaged takes what the attribution does not reach of the
    // total. An attribution that exceeds the total, or that names OtherManaged itself, is refused with
    // ArgumentException: the measurement and the attribution disagree.
    public static SideFootprint Of(string side, FootprintPhaseEnum phase, long managedRetainedBytes, long nativeGrantedBytes,
        IReadOnlyDictionary<FootprintComponentEnum, long> attributed)
    {
        ArgumentNullException.ThrowIfNull(side);
        ArgumentNullException.ThrowIfNull(attributed);
        ArgumentOutOfRangeException.ThrowIfNegative(managedRetainedBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(nativeGrantedBytes);

        if (attributed.ContainsKey(FootprintComponentEnum.OtherManaged))
        {
            throw new ArgumentException("OtherManaged is what the attribution does not reach; an attribution does not name it.", nameof(attributed));
        }

        var total = managedRetainedBytes + nativeGrantedBytes;
        var reached = attributed.Values.Sum();

        if (attributed.Values.Any(bytes => bytes < 0) || reached > total)
        {
            // No figure in the message: no total is shown before the figures are released.
            throw new ArgumentException($"The attribution of {side} reaches beyond its measured total: the measurement and the attribution disagree.", nameof(attributed));
        }

        var components = Enum.GetValues<FootprintComponentEnum>()
            .Select(kind => new FootprintComponent(kind, kind == FootprintComponentEnum.OtherManaged ? total - reached : attributed.GetValueOrDefault(kind)))
            .ToList();

        return new SideFootprint(side, phase, managedRetainedBytes, nativeGrantedBytes, components);
    }
}
