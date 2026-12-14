using System.Buffers;
using System.Security.Cryptography;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Writes;

// The version and schema identify the encoding before its first member.
// Bound scratch to one frame even for a request spanning many arrays.
internal sealed class RequestHash : IBufferWriter<byte>, IDisposable
{
    private readonly byte[] _buffer = ArrayPool<byte>.Shared.Rent(Protocol.MaxDataPayload);
    private int _used;
    private IncrementalHash? _hash;

    public RequestHash(LatticeFingerprint schema)
    {
        _buffer[0] = 1;
        schema.WriteTo(_buffer.AsSpan(1));
        _used = 1 + SHA256.HashSizeInBytes;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        if (_buffer.Length - _used < Math.Max(1, sizeHint))
        {
            _hash ??= IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            _hash.AppendData(_buffer.AsSpan(0, _used));
            _used = 0;
        }

        return _buffer.AsMemory(_used);
    }

    public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

    public void Advance(int count) => _used += count;

    public byte[] Finish()
    {
        var tail = _buffer.AsSpan(0, _used);
        if (_hash is null)
        {
            return SHA256.HashData(tail);
        }

        _hash.AppendData(tail);
        return _hash.GetHashAndReset();
    }

    public void Dispose()
    {
        _hash?.Dispose();
        ArrayPool<byte>.Shared.Return(_buffer);
    }
}
