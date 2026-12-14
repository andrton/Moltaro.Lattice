using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Moltaro.Lattice.Engine.Writes;

// The last confirmed UTC floor and generations that can still admit or have
// outstanding promises. Each candidate is private to one provider call. Only a
// successful admission installs it, including a state-only clock advance.
// A missing generation can never be issued again. Receipt rows remain in the
// provider until retirement (docs/design/operation-retry-protocol.md).
internal sealed class AdmissionState
{
    private readonly record struct Window(long Number, long Start, long Retention, long PromisedUntil);

    private const int Version = 1;
    private const int HeaderSize = sizeof(int) + 2 * sizeof(long);
    private const int WindowSize = 4 * sizeof(long);
    private const int DigestSize = SHA256.HashSizeInBytes;
    private static readonly long Period = WriteCoordinator.GenerationDuration.Ticks;

    private readonly Window[] _windows;
    private readonly long _firstOpen;

    private AdmissionState(long floor, long firstOpen, Window[] windows)
    {
        Floor = floor;
        _firstOpen = firstOpen;
        _windows = windows;
    }

    public long Floor { get; }
    public long Generation => _windows[^1].Number;
    public long Retention => _windows[^1].Retention;
    public bool Due(long now) => now - _windows[^1].Start >= Period;
    public bool Accepts(long generation) => generation >= _firstOpen && generation <= Generation;

    public static AdmissionState Open(LatticePersistenceHead head, long now, long retention)
    {
        if (head.AdmissionState.IsEmpty)
        {
            if (head.Sequence != 0 || head.LastRootId != 0)
            {
                throw Damaged();
            }

            return new AdmissionState(now, 1, [new Window(1, now, retention, 0)]);
        }

        return Read(head.AdmissionState.Span).Advance(now, retention);
    }

    public AdmissionState Advance(long now, long retention)
    {
        var floor = Math.Max(Floor, now);
        var current = _windows[^1];
        var periods = (floor - current.Start) / Period;
        if (periods == 0 && retention == current.Retention)
        {
            return new AdmissionState(floor, _firstOpen, (Window[])_windows.Clone());
        }

        var changed = retention != current.Retention;
        var generation = checked(current.Number + Math.Max(1L, periods));
        var start = changed ? floor : current.Start + periods * Period;
        var firstOpen = changed ? generation : generation - 1;
        var windows = new List<Window>();
        foreach (var window in _windows)
        {
            if (window.Number >= firstOpen || window.PromisedUntil > floor)
            {
                windows.Add(window);
            }
        }

        if (!changed && periods > 1)
        {
            windows.Add(new Window(firstOpen, start - Period, retention, 0));
        }

        windows.Add(new Window(generation, start, retention, 0));
        return new AdmissionState(floor, firstOpen, windows.ToArray());
    }

    // Only the current generation or its immediate predecessor is open.
    public LatticePersistenceAdmission Admit(OperationIdentity operation)
    {
        var index = _windows.Length - 1 - (int)(Generation - operation.Id.Generation);
        ref var window = ref _windows[index];
        var admitted = new DateTimeOffset(Floor, TimeSpan.Zero);
        var expires = admitted.AddTicks(window.Retention);
        window = window with { PromisedUntil = Math.Max(window.PromisedUntil, expires.UtcTicks) };
        return new LatticePersistenceAdmission(operation.Id, operation.Fingerprint, admitted, expires);
    }

    public byte[] Encode()
    {
        var data = new byte[checked(HeaderSize + _windows.Length * WindowSize + DigestSize)];
        BinaryPrimitives.WriteInt32LittleEndian(data, Version);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(4), Floor);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(12), _firstOpen);
        var row = data.AsSpan(HeaderSize);
        foreach (var window in _windows)
        {
            BinaryPrimitives.WriteInt64LittleEndian(row, window.Number);
            BinaryPrimitives.WriteInt64LittleEndian(row[8..], window.Start);
            BinaryPrimitives.WriteInt64LittleEndian(row[16..], window.Retention);
            BinaryPrimitives.WriteInt64LittleEndian(row[24..], window.PromisedUntil);
            row = row[WindowSize..];
        }

        SHA256.HashData(data.AsSpan(..^DigestSize), row);
        return data;
    }

    private static AdmissionState Read(ReadOnlySpan<byte> data)
    {
        var length = data.Length - HeaderSize - DigestSize;
        if (length < WindowSize || length % WindowSize != 0 ||
            BinaryPrimitives.ReadInt32LittleEndian(data) != Version ||
            !data[^DigestSize..].SequenceEqual(SHA256.HashData(data[..^DigestSize])))
        {
            throw Damaged();
        }

        var floor = BinaryPrimitives.ReadInt64LittleEndian(data[4..]);
        var firstOpen = BinaryPrimitives.ReadInt64LittleEndian(data[12..]);
        if (floor < 0 || floor > DateTimeOffset.MaxValue.UtcTicks || firstOpen <= 0)
        {
            throw Damaged();
        }

        var windows = new Window[length / WindowSize];
        var rows = data[HeaderSize..];
        long last = 0;
        foreach (ref var window in windows.AsSpan())
        {
            window = new Window(BinaryPrimitives.ReadInt64LittleEndian(rows),
                BinaryPrimitives.ReadInt64LittleEndian(rows[8..]),
                BinaryPrimitives.ReadInt64LittleEndian(rows[16..]),
                BinaryPrimitives.ReadInt64LittleEndian(rows[24..]));
            if (window.Number <= last || window.Start < 0 || window.Start > floor ||
                !LatticeDatabaseOptions.IsFiniteTimeout(TimeSpan.FromTicks(window.Retention)) ||
                window.PromisedUntil < 0 || window.PromisedUntil > DateTimeOffset.MaxValue.UtcTicks)
            {
                throw Damaged();
            }

            last = window.Number;
            rows = rows[WindowSize..];
        }

        if (last != firstOpen && (last - 1 != firstOpen || windows.Length < 2 || windows[^2].Number != firstOpen))
        {
            throw Damaged();
        }

        return new AdmissionState(floor, firstOpen, windows);
    }

    private static LatticeException Damaged() =>
        new(LatticeErrorEnum.Unavailable, "The durable admission state is missing or damaged.");
}
