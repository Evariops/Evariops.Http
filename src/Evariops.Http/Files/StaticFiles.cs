using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using Evariops.Http.Protocol;
using Microsoft.Win32.SafeHandles;

namespace Evariops.Http.Files;

/// <summary>
/// The files of a directory. Of one that has it beside it, the variant compressed with Brotli goes to who accepts it. What was read is kept by a
/// <see cref="FileCache"/>, which looks at the disk on each request; a larger file is read each time, piece by piece as its client takes it.
/// </summary>
public static class StaticFiles
{
    private const int MostName = 512;

    /// <summary>Serves the files below a directory, for a route that ends with a slash.</summary>
    /// <param name="directory">The directory: nothing outside of it is served, but what a link in it names.</param>
    /// <param name="cache">What keeps their contents, which may have those of other directories too. Without one, they get one of their own, of 64 MiB.</param>
    public static Handler Of(string directory, FileCache? cache = null)
    {
        directory = Path.GetFullPath(directory);
        byte[] root = Encoding.UTF8.GetBytes(Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar);
        cache ??= new FileCache();
        return exchange => Serve(exchange, root, cache);
    }

    private static ValueTask Serve(Exchange exchange, byte[] root, FileCache cache)
    {
        Span<byte> path = stackalloc byte[root.Length + MostName + 3];
        root.CopyTo(path);
        if (!TryName(exchange.Rest, path[root.Length..], out int length))
        {
            exchange.Respond(404);
            return default;
        }

        length += root.Length;
        ReadOnlySpan<byte> type = TypeOf(path[..length]);
        exchange.AddHeader("vary"u8, "accept-encoding"u8);
        if (exchange.TryGetHeader("accept-encoding"u8, out ReadOnlySpan<byte> accepted) && Grammar.Accepts(accepted, "br"u8))
        {
            ".br"u8.CopyTo(path[length..]);
            if (TryRespond(exchange, cache, path[..(length + 3)], type, "br"u8, out ValueTask compressed))
                return compressed;
        }

        if (!TryRespond(exchange, cache, path[..length], type, default, out ValueTask sent))
            exchange.Respond(404);
        return sent;
    }

    /// <summary>False when there is no such file.</summary>
    private static bool TryRespond(Exchange exchange, FileCache cache, ReadOnlySpan<byte> path, ReadOnlySpan<byte> type, ReadOnlySpan<byte> coding, out ValueTask sent)
    {
        sent = default;
        SafeFileHandle? file = null;
        switch (cache.Find(path, out ReadOnlyMemory<byte> contents))
        {
            case FileCache.Found.Nothing:
            case FileCache.Found.File when (file = Open(path, isVariant: !coding.IsEmpty)) is null:
                return false;
        }

        if (!coding.IsEmpty)
            exchange.AddHeader("content-encoding"u8, coding);
        if (file is null)
            exchange.RespondWith(type, contents);
        else
            sent = Read(exchange, type, file);
        return true;
    }

    /// <summary>Null when it was removed since it was found. A variant that cannot be opened is done without: the file itself is there.</summary>
    private static SafeFileHandle? Open(ReadOnlySpan<byte> path, bool isVariant)
    {
        try
        {
            return File.OpenHandle(Encoding.UTF8.GetString(path), options: FileOptions.SequentialScan);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException || (isVariant && e is (IOException or UnauthorizedAccessException)))
        {
            return null;
        }
    }

    /// <summary>One that is not kept.</summary>
    private static ValueTask Read(Exchange exchange, ReadOnlySpan<byte> type, SafeFileHandle file)
    {
        long length;
        try
        {
            length = RandomAccess.GetLength(file);
            exchange.Start(type, length);
        }
        catch
        {
            file.Dispose();
            throw;
        }

        return Send(exchange, file, length);
    }

    /// <summary>
    /// A file of any size, of which no more is in memory than what the client is about to take. Its beginning is read at once: a connection that is asked for many files counts what it holds of the first
    /// before it is asked for the next.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask Send(Exchange exchange, SafeFileHandle file, long length)
    {
        const int Piece = 64 * 1024;
        byte[] piece = ArrayPool<byte>.Shared.Rent(Piece);
        try
        {
            for (long at = 0; at < length && exchange.Verb != Verb.Head;)
            {
                Memory<byte> room = piece.AsMemory(0, (int)Math.Min(Piece, length - at)); // of what was told, whatever is added to it meanwhile
                int count = at == 0 ? RandomAccess.Read(file, room.Span, at) : await RandomAccess.ReadAsync(file, room, at).ConfigureAwait(false);
                if (count == 0)
                    return; // it is shorter now: the client sees that
                await exchange.WriteAsync(new ReadOnlySequence<byte>(room[..count])).ConfigureAwait(false);
                at += count;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(piece); // a piece is copied, or has left, once it is written
            file.Dispose();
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
