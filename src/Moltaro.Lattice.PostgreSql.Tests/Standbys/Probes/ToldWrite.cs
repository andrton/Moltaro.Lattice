namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Probes;

// One write of an application and what each call for it was told: the first, every repeat with its operation ID, and each
// status request or read that showed it.
internal sealed class ToldWrite(int writer, long[] ids, long value, int bytes)
{
    private readonly Lock _gate = new();
    private readonly List<string> _told = [];
    private LatticeOperationId? _operation;
    private bool _shown;
    private bool _onlyRefused = true;

    // The entities of the write, each with this value and as many bytes.
    public long[] Ids { get; } = ids;

    public long Value { get; } = value;

    public int Bytes { get; } = bytes;

    public LatticeOperationId? Operation
    {
        get
        {
            lock (_gate)
            {
                return _operation;
            }
        }
    }

    // Somebody was told that the write is done.
    public bool Shown
    {
        get
        {
            lock (_gate)
            {
                return _shown;
            }
        }
    }

    // Every call for it was told that it did not run.
    public bool OnlyRefused
    {
        get
        {
            lock (_gate)
            {
                return _onlyRefused && !_shown;
            }
        }
    }

    public void Tell(TimeSpan at, LatticeOperationId? operation, Exception? failure)
    {
        var error = failure as LatticeException;
        lock (_gate)
        {
            _operation ??= operation ?? error?.OperationId;
            _shown |= failure is null;
            _onlyRefused &= error?.Error == LatticeErrorEnum.Unavailable;
            Add(at, failure is null ? "success" : error?.Error.ToString() ?? failure.GetType().Name);
        }
    }

    public void Show(TimeSpan at, string how)
    {
        lock (_gate)
        {
            _shown = true;
            Add(at, how);
        }
    }

    public override string ToString()
    {
        lock (_gate)
        {
            return $"writer {writer}, value {Value} of {string.Join("+", Ids)}, {Bytes} bytes, {_operation}: {string.Join(", ", _told)}";
        }
    }

    private void Add(TimeSpan at, string what)
    {
        if (_told.Count < 12)
        {
            _told.Add($"{what} at {at.TotalSeconds:F2} s");
        }
    }
}
