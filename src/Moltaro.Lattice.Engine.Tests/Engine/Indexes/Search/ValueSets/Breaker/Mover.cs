namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Breaker;

// An entity that writes move between the values of a set. A search that builds one runs a code on its thread, once for each
// object and with it, its Id set, outside the protection of reads: the code of an application, which may write.
internal sealed class Mover
{
    [ThreadStatic]
    private static Action<Mover>? _atBuild;

    private long _version;

    public long Id { get; set; }

    public int Kind { get; set; } = 7;

    public string Zone { get; set; } = "z";

    public bool Flag { get; set; } = true;

    public int? Group { get; set; }

    public string? Tag { get; set; }

    public long? Number { get; set; }

    public int? Slot { get; set; }

    public long Version
    {
        get => _version;
        set
        {
            _version = value;

            // What the code writes and reads builds its objects without it.
            if (_atBuild is { } code)
            {
                _atBuild = null;

                try
                {
                    code(this);
                }
                finally
                {
                    _atBuild = code;
                }
            }
        }
    }

    // Runs the read on this thread with the code at every object it builds.
    public static T Reading<T>(Action<Mover> atBuild, Func<T> read)
    {
        _atBuild = atBuild;

        try
        {
            return read();
        }
        finally
        {
            _atBuild = null;
        }
    }
}
