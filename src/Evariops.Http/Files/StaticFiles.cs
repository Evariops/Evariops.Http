using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;
using Evariops.Http.Buffers;
using Evariops.Http.Protocol;
using Evariops.IO.Rings.Transport;

namespace Evariops.Http.Files;

/// <summary>
/// The files of a directory. Of one that has it beside it, the variant compressed with Brotli goes to who accepts it. What was read is kept by a
/// <see cref="FileCache"/>, which looks at the disk on each request; a larger file is read each time, piece by piece as its client takes it.
/// </summary>
/// <remarks>
/// Each response says which version of the file it is of (<c>etag</c>, <c>last-modified</c>). A client that has that one already gets a 304 and no file, and one that has the beginning of it may ask for the rest
/// alone (<c>range</c>), one part at a time.
/// </remarks>
public static class StaticFiles
{
    private const int MostName = 512;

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
        byte[] keeping = Encoding.UTF8.GetBytes(cacheControl ?? "");
        if (!Grammar.IsWholeValue(keeping))
            throw new ArgumentException("This is no value of a field.", nameof(cacheControl));
        directory = Path.GetFullPath(directory);
        byte[] root = Encoding.UTF8.GetBytes(Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar);
        cache ??= new FileCache();
        return exchange => Serve(exchange, root, cache, keeping);
    }

    private static ValueTask Serve(Exchange exchange, byte[] root, FileCache cache, byte[] keeping)
    {
        Span<byte> path = stackalloc byte[root.Length + MostName + Brotli.Length];
        root.CopyTo(path);
        if (!TryName(exchange.Rest, path[root.Length..], out int length))
        {
            exchange.Respond(404);
            return default;
        }

        exchange.AddKnown("vary"u8, "accept-encoding"u8);
        bool takesBrotli = exchange.TryGetHeader("accept-encoding"u8, out ReadOnlySpan<byte> accepted) && Grammar.Accepts(accepted, "br"u8);
        return Respond(exchange, cache, keeping, path[..(root.Length + length + Brotli.Length)], takesBrotli, mayWait: exchange.Watch.ServingRing is null);
    }

    private static ReadOnlySpan<byte> Brotli => ".br"u8;

    /// <summary>Sends a file, or its variant. Its path has room behind it for what the name of the variant has more. A thread that may not wait for the disk has a ring do it.</summary>
    private static ValueTask Respond(Exchange exchange, FileCache cache, byte[] keeping, Span<byte> path, bool takesBrotli, bool mayWait)
    {
        ReadOnlySpan<byte> name = path[..^Brotli.Length];
        if (takesBrotli)
        {
            Brotli.CopyTo(path[name.Length..]);
            if (TryRespond(exchange, cache, keeping, path, TypeOf(name), isVariant: true, mayWait, out ValueTask compressed))
                return compressed;
        }

        if (!TryRespond(exchange, cache, keeping, name, TypeOf(name), isVariant: false, mayWait, out ValueTask sent))
            exchange.Respond(404);
        return sent;
    }

    /// <summary>False when there is no such file.</summary>
    [SkipLocalsInit]
    private static bool TryRespond(Exchange exchange, FileCache cache, byte[] keeping, ReadOnlySpan<byte> path, ReadOnlySpan<byte> type, bool isVariant, bool mayWait, out ValueTask sent)
    {
        sent = default;
        RingFileSource? file = null;
        switch (cache.Find(path, mayWait, out KeptFile? kept))
        {
            case FileCache.Found.Nothing:
            case FileCache.Found.File when (file = Open(path, isVariant)) is null:
                return false;
            case FileCache.Found.OnDisk:
                sent = Fetch(exchange, cache, keeping, [.. path, .. isVariant ? default : Brotli], isVariant);
                return true;
        }

        FileIdentity identity = default;
        if (file is not null)
            FileIdentity.TryRead(file.Handle, out identity); // of the one that is open: its name may be that of another by now
        Validators version = kept is not null ? kept.Validators : Validators.Of(identity, stackalloc byte[Validators.Most]);
        long length = kept?.Contents.Length ?? file!.Length;
        Conditions.Answer answer = Conditions.Judge(exchange, version, length, out long from, out long count);
        if (answer is not (Conditions.Answer.Whole or Conditions.Answer.Part))
        {
            file?.Dispose();
            RespondWithout(exchange, answer, version, keeping, length);
            return true;
        }

        bool isCounted = file is not null && exchange.Watch.ServingRing is not null && !exchange.TakesFiles;
        if (isCounted && !HeldBytes.TryTake(Piece))
        {
            file!.Dispose();
            exchange.Respond(503);
            return true;
        }

        if (isVariant)
            exchange.AddKnown("content-encoding"u8, "br"u8);
        Describe(exchange, version, keeping);
        exchange.AddKnown("accept-ranges"u8, "bytes"u8);
        if (answer == Conditions.Answer.Part)
        {
            exchange.Status = 206;
            AddContentRange(exchange, from, count, length);
        }

        if (kept is not null)
            exchange.RespondWith(type, kept.Contents.AsMemory((int)from, (int)count));
        else
            sent = Read(exchange, type, file!, from, count, isCounted);
        return true;
    }

    /// <summary>What a client keeps beside a file: which version it is, and for how long it may do without asking.</summary>
    private static void Describe(Exchange exchange, in Validators version, byte[] keeping)
    {
        if (keeping.Length > 0)
            exchange.AddKnown("cache-control"u8, keeping);
        if (!version.Tag.IsEmpty)
            exchange.AddKnown("etag"u8, version.Tag);
        if (!version.Date.IsEmpty)
            exchange.AddKnown("last-modified"u8, version.Date);
    }

    /// <summary>A response that has nothing of the file: the client has it, or asked for what there is not.</summary>
    private static void RespondWithout(Exchange exchange, Conditions.Answer answer, in Validators version, byte[] keeping, long length)
    {
        switch (answer)
        {
            case Conditions.Answer.NotModified:
                Describe(exchange, version, keeping);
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
    private static void AddContentRange(Exchange exchange, long from, long count, long length)
    {
        Span<byte> text = stackalloc byte[80];
        int written;
        if (count == 0)
            Utf8.TryWrite(text, $"bytes */{length}", out written);
        else
            Utf8.TryWrite(text, $"bytes {from}-{from + count - 1}/{length}", out written);
        exchange.AddKnown("content-range"u8, text[..written]);
    }

    /// <summary>Null when it was removed since it was found. A variant that cannot be opened is done without: the file itself is there.</summary>
    private static RingFileSource? Open(ReadOnlySpan<byte> path, bool isVariant)
    {
        string name = Encoding.UTF8.GetString(path);
        if (RingFileSource.TryOpen(name) is { } file)
            return file;
        try
        {
            File.OpenHandle(name).Dispose(); // which says why
            return RingFileSource.TryOpen(name);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException || (isVariant && e is (IOException or UnauthorizedAccessException)))
        {
            return null;
        }
    }

    /// <summary>
    /// One that would be kept, and that a disk has to bring first: a ring waits for it, and the thread serves the others meanwhile. It is read piece after piece, and nothing of it stays here but in the system's
    /// cache, from where it is then read at once: of many clients that ask for it at the same time, one alone has it brought into memory.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask Fetch(Exchange exchange, FileCache cache, byte[] keeping, byte[] path, bool isVariant)
    {
        if (!HeldBytes.TryTake(Piece))
        {
            exchange.Respond(503); // there is no memory left for it to come in
            return;
        }

        byte[] piece = ArrayPool<byte>.Shared.Rent(Piece);
        try
        {
            using RingFileSource? file = Open(path.AsSpan(0, isVariant ? path.Length : path.Length - Brotli.Length), isVariant);
            long length = file?.Length ?? 0;
            for (long at = 0; at < length;)
            {
                Memory<byte> room = piece.AsMemory(0, (int)Math.Min(Piece, length - at));
                int count = await file!.ReadAsync(at, room, next: length - at - room.Length).ConfigureAwait(false);
                if (count == 0)
                    break;
                at += count;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(piece);
            HeldBytes.Give(Piece);
        }

        await Respond(exchange, cache, keeping, path, takesBrotli: isVariant, mayWait: true).ConfigureAwait(false);
    }

    /// <summary>One that is not kept, or a part of it.</summary>
    private static ValueTask Read(Exchange exchange, ReadOnlySpan<byte> type, RingFileSource file, long from, long count, bool isCounted)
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

        return Send(exchange, file, from, from + count, isCounted);
    }

    private static void End(RingFileSource file, bool isCounted)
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
    private static async ValueTask Send(Exchange exchange, RingFileSource file, long from, long end, bool isCounted)
    {
        byte[]? piece = null;
        try
        {
            for (long at = from; at < end && exchange.Verb != Verb.Head;)
            {
                int count;
                if (exchange.TakesFiles)
                {
                    count = await exchange.WriteFileAsync(file, at, end - at).ConfigureAwait(false);
                    if (count == 0)
                        return;
                    at += count;
                    continue;
                }

                piece ??= ArrayPool<byte>.Shared.Rent(Piece);
                Memory<byte> room = piece.AsMemory(0, (int)Math.Min(Piece, end - at)); // of what was told, whatever is added to it meanwhile
                count = exchange.Watch.ServingRing is not null ? await file.ReadAsync(at, room, next: end - at - room.Length).ConfigureAwait(false)
                    : at == from ? RandomAccess.Read(file.Handle, room.Span, at)
                    : await RandomAccess.ReadAsync(file.Handle, room, at).ConfigureAwait(false);
                if (count == 0)
                    return; // it is shorter now: the client sees that
                await exchange.WriteAsync(new ReadOnlySequence<byte>(room[..count])).ConfigureAwait(false);
                at += count;
            }
        }
        finally
        {
            if (piece is not null)
                ArrayPool<byte>.Shared.Return(piece); // a piece is copied, or has left, once it is written
            End(file, isCounted);
        }
    }

    /// <summary>A name below the directory: no part of it goes up, nor starts anew.</summary>
    private static bool TryName(ReadOnlySpan<byte> path, Span<byte> into, out int length)
    {
        length = 0;
        if (path.IsEmpty || path.Length > MostName || path.IndexOf("%2F"u8) >= 0 || !UriText.TryUnescape(path, into, out length))
            return false; // a slash that is part of a name is in no name here, and would hide from the routes where it leads
        ReadOnlySpan<byte> name = into[..length];
        if (name.IndexOfAny((byte)0, (byte)'\\') >= 0)
            return false;
        while (true)
        {
            int end = name.IndexOf((byte)'/');
            ReadOnlySpan<byte> one = end < 0 ? name : name[..end];
            if (one.IsEmpty || one.SequenceEqual("."u8) || one.SequenceEqual(".."u8))
                return false;
            if (end < 0)
                return true;
            name = name[(end + 1)..];
        }
    }

    private static ReadOnlySpan<byte> TypeOf(ReadOnlySpan<byte> path)
    {
        ReadOnlySpan<byte> extension = path[(path.LastIndexOf((byte)'.') + 1)..];
        return extension.SequenceEqual("css"u8) ? "text/css"u8
            : extension.SequenceEqual("js"u8) ? "text/javascript"u8
            : extension.SequenceEqual("html"u8) ? "text/html; charset=utf-8"u8
            : extension.SequenceEqual("json"u8) ? "application/json"u8
            : extension.SequenceEqual("svg"u8) ? "image/svg+xml"u8
            : extension.SequenceEqual("webp"u8) ? "image/webp"u8
            : extension.SequenceEqual("woff2"u8) ? "font/woff2"u8
            : extension.SequenceEqual("png"u8) ? "image/png"u8
            : extension.SequenceEqual("jpg"u8) ? "image/jpeg"u8
            : extension.SequenceEqual("txt"u8) ? "text/plain"u8
            : "application/octet-stream"u8;
    }
}
