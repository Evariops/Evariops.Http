using System.Buffers;
using ManagedCompressions.Brotli;
using ManagedCompressions.Zlib;
using Evariops.Http.Protocol;

namespace Evariops.Http.Compression;

/// <summary>A response compressed for who accepts it, whole and in one go: it is all there when it is compressed.</summary>
internal static class ResponseCompression
{
    private const int Least = 256; // below, the headers weigh more than what is gained

    [ThreadStatic]
    private static BrotliCompressor? t_brotli;

    [ThreadStatic]
    private static ZlibCompressor? t_gzip;

    public static void Respond(Exchange exchange, ReadOnlySpan<byte> contentType, ReadOnlySpan<byte> body, ReadOnlySpan<byte> accepted)
    {
        bool isBrotli = !accepted.IsEmpty && Grammar.Accepts(accepted, "br"u8);
        if (accepted.IsEmpty || body.Length < Least || (!isBrotli && !Grammar.Accepts(accepted, "gzip"u8)))
        {
            exchange.Respond(contentType, body);
            return;
        }

        byte[] into = ArrayPool<byte>.Shared.Rent(isBrotli ? BrotliCompressor.GetMaxCompressedLength(body.Length) : ZlibCompressor.GetMaxCompressedLength(body.Length, ZlibFormat.Gzip));
        bool isDone = isBrotli
            ? (t_brotli ??= new BrotliCompressor(quality: 1)).TryCompress(body, into, out int length)
            : (t_gzip ??= new ZlibCompressor(1, ZlibFormat.Gzip)).TryCompress(body, into, out length);
        exchange.AddHeader("vary"u8, "accept-encoding"u8);
        if (isDone)
            exchange.AddHeader("content-encoding"u8, isBrotli ? "br"u8 : "gzip"u8);
        exchange.Respond(contentType, isDone ? into.AsSpan(0, length) : body);
        ArrayPool<byte>.Shared.Return(into);
    }
}
