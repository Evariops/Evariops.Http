using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Unicode;
using Evariops.Http.Buffers;
using Evariops.Http.Protocol;

namespace Evariops.Http.Files;

/// <summary>
/// The files of a directory. Of one that has it beside it, the variant compressed with Brotli goes to who accepts it. What was read is kept by a
/// <see cref="FileCache"/>, which looks at the disk on each request; a larger file is read each time, piece by piece as its client takes it.
/// </summary>
/// <remarks>
/// Each response says which version of the file it is of (<c>etag</c>, <c>last-modified</c>). A client that has that one already gets a 304 and no file, and one that has the beginning of it may ask for the rest
/// alone (<c>range</c>), one part at a time. On Windows a file is served by its name in any case of its letters, and by the short one that a volume may give it (<c>LONGNA~1.TXT</c>): what a route is to keep from
/// clients is not to be in such a directory.
/// </remarks>
public static class StaticFiles
{
    /// <summary>Serves the files below a directory, for a route that ends with <c>{*path}</c>. <see cref="Routes.MapFiles"/> makes that route too.</summary>
    /// <param name="directory">The directory: nothing outside of it is served, but what a link in it names.</param>
    /// <param name="cache">What keeps their contents, which may have those of other directories too. Without one, they get one of their own, of 64 MiB.</param>
    /// <param name="cacheControl">
    /// How long a client may go on with a file that it has, as <c>cache-control</c> says it. By default it asks each time whether the file has changed, and is not sent it again when it has not. Files whose names
    /// change with their contents need not be asked for again: <c>public, max-age=31536000, immutable</c>. With null nothing is said, and a browser then asks for none that has not changed in a long time.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="cacheControl"/> is no value of a field.</exception>
    public static Handler Of(string directory, FileCache? cache = null, string? cacheControl = "no-cache")
    {
        var words = new Words(cacheControl);
        byte[] root = FileNames.RootOf(directory);
        cache ??= new FileCache();
        Handler files = null!;
        return files = exchange =>
        {
            exchange.Core.IsServedBy(files);
            return Serve(exchange.Core, root, cache, words);
        };
    }

    /// <summary>What a response says of a file, beside what is known of the file itself.</summary>
    private sealed class Words
    {
        /// <summary>For how long a client may keep it. Nothing, when that is not said.</summary>
        public byte[] Keeping { get; }

        /// <summary>That a browser is to save it, and by what name (RFC 6266). Nothing, for one that it may show.</summary>
        public byte[] Disposition { get; }

        public Words(string? cacheControl, string? downloadName = null)
        {
            Keeping = Encoding.UTF8.GetBytes(cacheControl ?? "");
            if (!Grammar.IsWholeValue(Keeping))
                throw new ArgumentException("This is no value of a field.", nameof(cacheControl));
            Disposition = downloadName is null ? [] : Encoding.ASCII.GetBytes(DispositionOf(downloadName));
        }

        /// <summary>A name that ASCII has not, or that quotes would cut, is told twice: escaped, for who knows of that, which all browsers do, and with something in the place of what the others would not read.</summary>
        private static string DispositionOf(string name)
        {
            static bool IsPlain(char c) => c is >= ' ' and <= '~' and not ('"' or '\\' or '%');

            string plain = string.Concat(name.Select(static c => IsPlain(c) ? c : '_'));
            return plain == name ? $"attachment; filename=\"{name}\"" : $"attachment; filename=\"{plain}\"; filename*=UTF-8''{Uri.EscapeDataString(name)}";
        }
    }

    private static readonly FileCache s_none = new(capacity: 0);

    /// <summary>Sends the one file that a handler names (<see cref="HttpResponse.SendFileAsync"/>), of which nothing is kept.</summary>
    internal static ValueTask SendAsync(ExchangeCore exchange, string directory, string name, string? contentType, string? downloadName, string? cacheControl)
    {
        var words = new Words(cacheControl, downloadName);
        exchange.CheckNotStarted();
        ValueTask sent = default;
        if (FileNames.KeyBelow(directory, name) is not { } path
            || !TryRespond(exchange, s_none, words, path, contentType is null ? FileTypes.Of(path) : Encoding.UTF8.GetBytes(contentType), isVariant: false, mayWait: true, joins: false, out sent))
            exchange.Respond(404);
        return sent;
    }

    private static ValueTask Serve(ExchangeCore exchange, byte[] root, FileCache cache, Words words)
    {
        Span<byte> path = stackalloc byte[root.Length + FileNames.Most + Brotli.Length];
        root.CopyTo(path);
        if (!FileNames.TryRead(exchange.Rest, path[root.Length..], OperatingSystem.IsWindows(), out int length))
        {
            exchange.Respond(404);
            return default;
        }

        exchange.AddKnown("vary"u8, "accept-encoding"u8);
        bool takesBrotli = exchange.TryGetHeader("accept-encoding"u8, out ReadOnlySpan<byte> accepted) && Grammar.Accepts(accepted, "br"u8);
        return Respond(exchange, cache, words, path[..(root.Length + length + Brotli.Length)], takesBrotli, mayWait: !exchange.Watch.IsServedByRing, joins: true);
    }

    private static ReadOnlySpan<byte> Brotli => ".br"u8;

    /// <summary>Sends a file, or its variant. Its path has room behind it for what the name of the variant has more. A thread that may not wait for the disk has a ring do it.</summary>
    private static ValueTask Respond(ExchangeCore exchange, FileCache cache, Words words, Span<byte> path, bool takesBrotli, bool mayWait, bool joins)
    {
        ReadOnlySpan<byte> name = path[..^Brotli.Length];
        if (takesBrotli)
        {
            Brotli.CopyTo(path[name.Length..]);
            if (TryRespond(exchange, cache, words, path, FileTypes.Of(name), isVariant: true, mayWait, joins, out ValueTask compressed))
                return compressed;
        }

        if (!TryRespond(exchange, cache, words, name, FileTypes.Of(name), isVariant: false, mayWait, joins, out ValueTask sent))
            exchange.Respond(404);
        return sent;
    }

    /// <summary>False when there is no such file.</summary>
    [SkipLocalsInit]
    private static bool TryRespond(ExchangeCore exchange, FileCache cache, Words words, ReadOnlySpan<byte> path, ReadOnlySpan<byte> type, bool isVariant, bool mayWait, bool joins, out ValueTask sent)
    {
        sent = default;
        OpenFile file = default;
        switch (cache.FindOrJoin(path, isVariant ? path[..^Brotli.Length] : default, exchange.IsOfFiles ? exchange.CameBefore : long.MaxValue, mayWait, joins, out KeptFile? kept, out Task<bool>? reading))
        {
            case FileCache.Found.Nothing:
            case FileCache.Found.File when !(file = Open(path, isVariant)).IsOpen:
                return false;
            case FileCache.Found.OnDisk when OperatingSystem.IsLinux(): // nobody else is told so
                sent = Fetch(new Exchange(exchange), cache, words, [.. path, .. isVariant ? default : Brotli], isVariant);
                return true;
            case FileCache.Found.Coming:
                sent = Join(new Exchange(exchange), cache, words, [.. path, .. isVariant ? default : Brotli], isVariant, mayWait, reading!);
                return true;
        }

        FileIdentity identity = default;
        if (file.IsOpen)
            FileIdentity.TryRead(file.Handle, out identity); // of the one that is open: its name may be that of another by now
        Validators version = kept is not null ? kept.Validators : Validators.Of(identity, stackalloc byte[Validators.Most]);
        long length = kept?.Contents.Length ?? file.Length;
        (long from, long count) = (0, length);
        Conditions.Answer answer = exchange.Status == 200 ? Conditions.Judge(exchange, version, length, out from, out count) : Conditions.Answer.Whole; // the page of an error is sent whole (RFC 9110, 13.2.1)
        if (answer is not (Conditions.Answer.Whole or Conditions.Answer.Part))
        {
            file.Dispose();
            RespondWithout(exchange, answer, version, words, length);
            return true;
        }

        bool isCounted = file.IsOpen && exchange.Watch.IsServedByRing && !exchange.TakesFiles;
        if (isCounted && !HeldBytes.TryTake(Piece))
        {
            file.Dispose();
            exchange.Respond(503);
            return true;
        }

        if (isVariant)
            exchange.AddKnown("content-encoding"u8, "br"u8);
        Describe(exchange, version, words);
        if (words.Disposition.Length > 0)
            exchange.AddKnown("content-disposition"u8, words.Disposition);
        exchange.AddKnown("accept-ranges"u8, "bytes"u8);
        if (answer == Conditions.Answer.Part)
        {
            exchange.Status = 206;
            AddContentRange(exchange, from, count, length);
        }

        if (kept is not null)
            exchange.RespondWith(type, kept.Contents.AsMemory((int)from, (int)count));
        else
            sent = Read(exchange, type, file, from, count, isCounted);
        return true;
    }

    /// <summary>What a client keeps beside a file: which version it is, and for how long it may do without asking.</summary>
    private static void Describe(ExchangeCore exchange, in Validators version, Words words)
    {
        if (words.Keeping.Length > 0)
            exchange.AddKnown("cache-control"u8, words.Keeping);
        if (!version.Tag.IsEmpty)
            exchange.AddKnown("etag"u8, version.Tag);
        if (!version.Date.IsEmpty)
            exchange.AddKnown("last-modified"u8, version.Date);
    }

    /// <summary>A response that has nothing of the file: the client has it, or asked for what there is not.</summary>
    private static void RespondWithout(ExchangeCore exchange, Conditions.Answer answer, in Validators version, Words words, long length)
    {
        switch (answer)
        {
            case Conditions.Answer.NotModified:
                Describe(exchange, version, words);
                exchange.Respond(304);
                break;
            case Conditions.Answer.NoSuchPart:
                AddContentRange(exchange, 0, 0, length);
                exchange.Respond(416);
                break;
            default:
                exchange.Respond(412);
                break;
        }
    }

    /// <summary>Which part of the file is sent, and of how much: <c>bytes 0-499/1234</c>. When there is none, how much there is: <c>bytes */1234</c>.</summary>
    [SkipLocalsInit]
    private static void AddContentRange(ExchangeCore exchange, long from, long count, long length)
    {
        Span<byte> text = stackalloc byte[80];
        int written;
        if (count == 0)
            Utf8.TryWrite(text, $"bytes */{length}", out written);
        else
            Utf8.TryWrite(text, $"bytes {from}-{from + count - 1}/{length}", out written);
        exchange.AddKnown("content-range"u8, text[..written]);
    }

    /// <summary>None when it was removed since it was found. A variant that cannot be opened is done without: the file itself is there.</summary>
    private static OpenFile Open(ReadOnlySpan<byte> path, bool isVariant)
    {
        try
        {
            return OpenFile.Open(Encoding.UTF8.GetString(path));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException || (isVariant && e is (IOException or UnauthorizedAccessException)))
        {
            return default;
        }
    }

    /// <summary>
    /// One that would be kept, and that a disk has to bring first: a ring waits for it, and the thread serves the others meanwhile. It is read piece after piece, and nothing of it stays here but in the system's
    /// cache, from where it is then read at once: of many clients that ask for it at the same time, one alone has it brought into memory.
    /// </summary>
    [SupportedOSPlatform("linux")]
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask Fetch(Exchange exchange, FileCache cache, Words words, byte[] path, bool isVariant)
    {
        if (!HeldBytes.TryTake(Piece))
        {
            exchange.Core.Respond(503); // there is no memory left for it to come in
            return;
        }

        byte[] piece = Arrays.Shared.Rent(Piece);
        try
        {
            using OpenFile file = Open(path.AsSpan(0, isVariant ? path.Length : path.Length - Brotli.Length), isVariant);
            long length = file.Length;
            for (long at = 0; at < length;)
            {
                Memory<byte> room = piece.AsMemory(0, (int)Math.Min(Piece, length - at));
                int count = await file.Source.ReadAsync(at, room, next: length - at - room.Length).ConfigureAwait(false);
                if (count == 0)
                    break;
                at += count;
            }
        }
        finally
        {
            Arrays.Shared.Return(piece);
            HeldBytes.Give(Piece);
        }

        await Respond(exchange.Core, cache, words, path, takesBrotli: isVariant, mayWait: true, joins: true).ConfigureAwait(false);
    }

    /// <summary>Sends a file that another request has read at this moment, once that is done. No thread waits for that.</summary>
    private static async ValueTask Join(Exchange exchange, FileCache cache, Words words, byte[] path, bool isVariant, bool mayWait, Task<bool> reading)
    {
        bool joins = await reading.ConfigureAwait(false);
        await Respond(exchange.Core, cache, words, path, takesBrotli: isVariant, mayWait, joins).ConfigureAwait(false);
    }

    /// <summary>One that is not kept, or a part of it.</summary>
    private static ValueTask Read(ExchangeCore exchange, ReadOnlySpan<byte> type, OpenFile file, long from, long count, bool isCounted)
    {
        try
        {
            exchange.Start(type, count);
        }
        catch
        {
            End(file, isCounted);
            throw;
        }

        return Send(new Exchange(exchange), file, from, from + count, isCounted);
    }

    private static void End(OpenFile file, bool isCounted)
    {
        file.Dispose();
        if (isCounted)
            HeldBytes.Give(Piece);
    }

    private const int Piece = 64 * 1024;

    /// <summary>
    /// A file of any size, of which no more is in memory than what the client is about to take, and nothing at all when it can be sent as it is on the disk. Its beginning is read at once if no disk is to be
    /// waited for: a connection that is asked for many files counts what it holds of the first before it is asked for the next.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask Send(Exchange exchange, OpenFile file, long from, long end, bool isCounted)
    {
        byte[]? piece = null;
        try
        {
            for (long at = from; at < end && exchange.Core.Verb != Verb.Head;)
            {
                int count;
                if (exchange.Core.TakesFiles)
                {
                    count = await exchange.Core.WriteFileAsync(file.Source, at, end - at).ConfigureAwait(false);
                    if (count == 0)
                        return;
                    at += count;
                    continue;
                }

                piece ??= Arrays.Shared.Rent(Piece);
                Memory<byte> room = piece.AsMemory(0, (int)Math.Min(Piece, end - at)); // of what was told, whatever is added to it meanwhile
                count = OperatingSystem.IsLinux() && exchange.Core.Watch.IsServedByRing ? await file.Source.ReadAsync(at, room, next: end - at - room.Length).ConfigureAwait(false)
                    : at == from ? RandomAccess.Read(file.Handle, room.Span, at)
                    : await RandomAccess.ReadAsync(file.Handle, room, at).ConfigureAwait(false);
                if (count == 0)
                    return; // it is shorter now: the client sees that
                ValueTask written = exchange.Core.WriteAsync(new BodyPiece(room[..count], piece)); // which is given away
                piece = null;
                await written.ConfigureAwait(false);
                at += count;
            }
        }
        finally
        {
            if (piece is not null)
                Arrays.Shared.Return(piece); // it was not written
            End(file, isCounted);
        }
    }
}
