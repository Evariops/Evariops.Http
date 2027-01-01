using System.Buffers;
using System.Buffers.Text;
using System.Text;
using ManagedCompressions.Brotli;
using ManagedCompressions.Zlib;
using ManagedCompressions.Zstd;
using Evariops.Http.Buffers;
using Evariops.Http.Protocol;

namespace Evariops.Http.Compression;

/// <summary>A response compressed as its client asks, whole and in one go: it is all there when it is compressed.</summary>
internal static class ResponseCompression
{
    internal enum Coding
    {
        None,
        Gzip,
        Brotli,
        Zstandard,
    }

    private const int Least = 256; // below, the headers weigh more than what is gained

    /// <summary>The bytes from which on Zstandard takes no more time than gzip. It makes less of a body at any length, 2 to 10 % on JSON and on text, and below it a server answers 3 to 6 % fewer requests for that.</summary>
    private const int LeastForZstandard = 16 * 1024;

    /// <summary>
    /// The bytes from which on Brotli makes less of a body than gzip does, all at the level that takes the least time. Below, gzip makes less of it, 2 to 12 % on JSON and on text, in less time at any length: what it finds
    /// again is near, and its codes are for the whole of it. Zstandard does better than Brotli in both, at any length.
    /// </summary>
    private const int LeastForBrotli = 64 * 1024;

    /// <summary>At its first level, whose window is of 512 KB at most: a client may refuse one of more than 8 MB (RFC 9659).</summary>
    private static readonly Spare<ZstdCompressor> s_zstandard = new(static () => new ZstdCompressor(level: 1), most: 2);
    private static readonly Spare<BrotliCompressor> s_brotli = new(static () => new BrotliCompressor(quality: 1), most: 2);
    private static readonly Spare<ZlibCompressor> s_gzip = new(static () => new ZlibCompressor(1, ZlibFormat.Gzip), most: 2);

    /// <summary>A response that the server makes itself, as JSON: what the client takes is looked at once there is something to gain, and unless somebody has said that it is not to be.</summary>
    public static void RespondUnlessTold(ExchangeCore exchange, ReadOnlySpan<byte> contentType, ReadOnlySpan<byte> body)
    {
        if (body.Length < Least || !exchange.MayBeCompressed)
            exchange.Respond(contentType, body);
        else
            Respond(exchange, contentType, body);
    }

    /// <summary>The same for a body that was made here, in pieces: they are taken from there.</summary>
    public static void RespondUnlessTold(ExchangeCore exchange, ReadOnlySpan<byte> contentType, Unsent body)
    {
        if (body.Length < Least || !exchange.MayBeCompressed || Wanted(exchange, body.Length) == Coding.None)
        {
            exchange.RespondWith(contentType, body);
            return;
        }

        byte[]? whole = null;
        if (!body.IsOne)
            whole = body.Join(); // a compressor takes one piece, and takes a hundred times longer than this
        if (TryRespond(exchange, contentType, whole is null ? body.Whole : whole.AsSpan(0, (int)body.Length)))
            body.Clear();
        else
            exchange.RespondWith(contentType, body);
        Unsent.GiveBack(whole);
    }

    private static Coding Wanted(ExchangeCore exchange, long length) => exchange.TryGetHeader("accept-encoding"u8, out ReadOnlySpan<byte> accepted) ? Choose(accepted, length) : Coding.None;

    /// <summary>The same for a body that lies in an array of the pool, which is given away.</summary>
    public static void RespondUnlessTold(ExchangeCore exchange, ReadOnlySpan<byte> contentType, ReadOnlyMemory<byte> body, byte[] array)
    {
        if (body.Length < Least || !exchange.MayBeCompressed || !TryRespond(exchange, contentType, body.Span))
            exchange.RespondWith(contentType, body, array);
        else
            Unsent.GiveBack(array);
    }

    public static void Respond(ExchangeCore exchange, ReadOnlySpan<byte> contentType, ReadOnlySpan<byte> body)
    {
        if (!TryRespond(exchange, contentType, body))
            exchange.Respond(contentType, body);
    }

    /// <summary>False when the body goes as it is, and has not gone: its client takes no other, or there is nothing to gain.</summary>
    private static bool TryRespond(ExchangeCore exchange, ReadOnlySpan<byte> contentType, ReadOnlySpan<byte> body)
    {
        Coding coding = body.Length >= Least ? Wanted(exchange, body.Length) : Coding.None;
        if (coding == Coding.None)
            return false;

        byte[] into = ArrayPool<byte>.Shared.Rent(coding switch
        {
            Coding.Zstandard => ZstdCompressor.GetMaxCompressedLength(body.Length),
            Coding.Brotli => BrotliCompressor.GetMaxCompressedLength(body.Length),
            _ => ZlibCompressor.GetMaxCompressedLength(body.Length, ZlibFormat.Gzip),
        });
        bool isDone = Compress(coding, body, into, out int length) && length < body.Length;
        exchange.AddKnown("vary"u8, "accept-encoding"u8);
        if (!isDone)
        {
            ArrayPool<byte>.Shared.Return(into);
            return false;
        }

        exchange.AddKnown("content-encoding"u8, coding switch
        {
            Coding.Zstandard => "zstd"u8,
            Coding.Brotli => "br"u8,
            _ => "gzip"u8,
        });
        exchange.RespondWith(contentType, into.AsMemory(0, length), into);
        return true;
    }

    private static bool Compress(Coding coding, ReadOnlySpan<byte> body, Span<byte> into, out int length)
    {
        bool isDone;
        switch (coding)
        {
            case Coding.Zstandard:
                ZstdCompressor zstandard = s_zstandard.Take();
                isDone = zstandard.Compress(body, into, out _, out length) == OperationStatus.Done;
                s_zstandard.Give(zstandard);
                return isDone;
            case Coding.Brotli:
                BrotliCompressor brotli = s_brotli.Take();
                isDone = brotli.TryCompress(body, into, out length);
                s_brotli.Give(brotli);
                return isDone;
            default:
                ZlibCompressor gzip = s_gzip.Take();
                isDone = gzip.TryCompress(body, into, out length);
                s_gzip.Give(gzip);
                return isDone;
        }
    }

    /// <summary>
    /// The coding that a client would rather have, of those that there are (RFC 9110, 12.5.3): the one of the greatest weight, and of those that are the same to it, the one that is best for so many bytes. A star is for those that
    /// are not named, but for Zstandard: who takes anything may well have been there before it. None, when the client would rather have the response as it is.
    /// </summary>
    internal static Coding Choose(ReadOnlySpan<byte> accepted, long length)
    {
        double zstandard = 0, brotli = -1, gzip = -1, asItIs = -1, others = 0; // -1: not named
        while (!accepted.IsEmpty)
        {
            int comma = accepted.IndexOf((byte)',');
            ReadOnlySpan<byte> one = Grammar.Trim(comma < 0 ? accepted : accepted[..comma]);
            accepted = comma < 0 ? default : accepted[(comma + 1)..];
            int parameter = one.IndexOf((byte)';');
            ReadOnlySpan<byte> name = parameter < 0 ? one : Grammar.Trim(one[..parameter]);
            double weight = parameter < 0 ? 1 : WeightOf(Grammar.Trim(one[(parameter + 1)..]));
            if (Ascii.EqualsIgnoreCase(name, "zstd"u8))
                zstandard = weight;
            else if (Ascii.EqualsIgnoreCase(name, "br"u8))
                brotli = weight;
            else if (Ascii.EqualsIgnoreCase(name, "gzip"u8))
                gzip = weight;
            else if (Ascii.EqualsIgnoreCase(name, "identity"u8))
                asItIs = weight;
            else if (name.SequenceEqual("*"u8))
                others = weight;
        }

        if (brotli < 0)
            brotli = others;
        if (gzip < 0)
            gzip = others;
        double best = Math.Max(zstandard, Math.Max(brotli, gzip));
        if (best <= 0 || asItIs > best)
            return Coding.None;
        bool takesGzip = gzip == best;
        if (zstandard == best && (length >= LeastForZstandard || !takesGzip))
            return Coding.Zstandard;
        return brotli == best && (length >= LeastForBrotli || !takesGzip) ? Coding.Brotli : Coding.Gzip;
    }

    private static double WeightOf(ReadOnlySpan<byte> parameter) =>
        parameter.Length > 2 && (parameter[0] | 0x20) == 'q' && parameter[1] == '=' && Utf8Parser.TryParse(parameter[2..], out double weight, out int used) && used == parameter.Length - 2 && double.IsFinite(weight) ? weight : 1;
}
