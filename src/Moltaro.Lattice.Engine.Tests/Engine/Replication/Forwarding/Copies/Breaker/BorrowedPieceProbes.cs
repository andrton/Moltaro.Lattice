using System.Buffers;
using System.Buffers.Binary;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Forwarding;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Copies.Breaker;

// Probes of the breaker, target B. A request borrows its first piece of 512 bytes from the shared pool until it is
// sized, grows or is complete (OutgoingMessage): the piece goes back exactly once and the complete request holds none
// of it. The test marks the array the pool gives next, finds it once among the next eight rents and overwrites it, so a
// request still reading it would send that. The probes follow one array through a pool that other threads rent from
// and a collection trims, so they run alone and without a collection.
[Collection<ManagedAllocationCollection>]
public sealed class BorrowedPieceProbes
{
    private const int First = 512;

    private const int Head = ForwardEncoding.IdLength + ForwardEncoding.TimeLeftLength;

    [Theory]
    [InlineData(ShapeEnum.Empty)]
    [InlineData(ShapeEnum.Unsized)]
    [InlineData(ShapeEnum.FillsTheFirstPiece)]
    [InlineData(ShapeEnum.GrowsUnsized)]
    [InlineData(ShapeEnum.AsksForALargerSpan)]
    [InlineData(ShapeEnum.Sized)]
    [InlineData(ShapeEnum.SizedToTheFirstPiece)]
    [InlineData(ShapeEnum.SizedTwice)]
    [InlineData(ShapeEnum.SizedAcrossFrames)]
    [InlineData(ShapeEnum.RefersOnly)]
    public void A_request_gives_its_borrowed_first_piece_back_once_and_sends_none_of_it(ShapeEnum shape)
    {
        var borrowed = ArrayPool<byte>.Shared.Rent(First);
        borrowed.AsSpan().Fill(0xA5);
        ArrayPool<byte>.Shared.Return(borrowed);

        var request = new OutgoingMessage();
        Assert.Same(borrowed, request.CurrentPiece);
        var body = Write(request, shape);
        request.Complete();

        Assert.NotSame(borrowed, request.CurrentPiece);
        Assert.NotSame(borrowed, request.WatchFirstPayload().Target);
        Assert.Equal(body, Sent(request));

        var rented = Enumerable.Range(0, 8).Select(_ => ArrayPool<byte>.Shared.Rent(First)).ToArray();
        try
        {
            Assert.Equal(1, rented.Count(array => ReferenceEquals(array, borrowed)));
            borrowed.AsSpan().Fill(0x5A);
            Assert.Equal(body, Sent(request));
        }
        finally
        {
            foreach (var array in rented)
            {
                ArrayPool<byte>.Shared.Return(array);
            }
        }
    }

    public enum ShapeEnum
    {
        Empty,
        Unsized,
        FillsTheFirstPiece,
        GrowsUnsized,
        AsksForALargerSpan,
        Sized,
        SizedToTheFirstPiece,
        SizedTwice,
        SizedAcrossFrames,
        RefersOnly,
    }

    // Writes the body of the shape and returns it.
    private static byte[] Write(OutgoingMessage request, ShapeEnum shape)
    {
        switch (shape)
        {
            case ShapeEnum.Empty:
                return [];

            case ShapeEnum.Unsized:
                return Written(request, 100);

            case ShapeEnum.FillsTheFirstPiece:
                return Written(request, First - sizeof(ulong));

            case ShapeEnum.GrowsUnsized:
                return Written(request, 600);

            case ShapeEnum.AsksForALargerSpan:
                {
                    var body = Pattern(1_000);
                    body.CopyTo(request.GetSpan(body.Length));
                    request.Advance(body.Length);
                    return body;
                }

            case ShapeEnum.Sized:
                return Sized(request, 100);

            case ShapeEnum.SizedToTheFirstPiece:
                return Sized(request, First - sizeof(ulong) - Head);

            case ShapeEnum.SizedTwice:
                {
                    var body = Pattern(Head + 150);
                    request.Write(body.AsSpan(0, Head));
                    request.SizeRest(1_000);
                    request.Write(body.AsSpan(Head, 100));
                    request.SizeRest(50);
                    request.Write(body.AsSpan(Head + 100));
                    return body;
                }

            case ShapeEnum.SizedAcrossFrames:
                return Sized(request, 3 * Protocol.MaxDataPayload);

            default:
                {
                    var body = Pattern(1_000);
                    request.SizeReferences(1);
                    request.Refer(new ReadOnlySequence<byte>(body));
                    return body;
                }
        }
    }

    private static byte[] Written(OutgoingMessage request, int length)
    {
        var body = Pattern(length);
        request.Write(body);
        return body;
    }

    // A head, then the request is sized for the rest, which follows.
    private static byte[] Sized(OutgoingMessage request, int rest)
    {
        var body = Pattern(Head + rest);
        request.Write(body.AsSpan(0, Head));
        request.SizeRest(rest);
        request.Write(body.AsSpan(Head));
        return body;
    }

    // The body the frames of the complete request carry after its length prefix, which has to be its length.
    private static byte[] Sent(OutgoingMessage request)
    {
        var sent = new List<byte>();
        for (var frame = 0; frame < request.FrameCount; frame++)
        {
            var payload = new byte[request.FrameLength(frame)];
            request.CopyFrame(frame, payload);
            sent.AddRange(payload);
        }

        Assert.Equal((ulong)request.BodyLength, BinaryPrimitives.ReadUInt64LittleEndian(sent.Take(sizeof(ulong)).ToArray()));
        return [.. sent.Skip(sizeof(ulong))];
    }

    private static byte[] Pattern(int length)
    {
        var bytes = new byte[length];
        for (var index = 0; index < length; index++)
        {
            bytes[index] = (byte)((index * 7) + 3);
        }

        return bytes;
    }
}
