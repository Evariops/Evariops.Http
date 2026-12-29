using System.Text;
using Evariops.Http.Protocol;

namespace Evariops.Http.Files;

/// <summary>
/// The files of a directory. Of one that has it beside it, the variant compressed with Brotli goes to who accepts it. What was read is kept by
/// <see cref="FileCache"/>, which looks at the disk on each request; a larger file is read each time.
/// </summary>
public static class StaticFiles
{
    private const int MostName = 512;

    /// <summary>Serves the files below a directory, for a route that ends with a slash.</summary>
    /// <param name="directory">The directory: nothing outside of it is served, but what a link in it names.</param>
    public static Handler Of(string directory)
    {
        byte[] root = Encoding.UTF8.GetBytes(Path.GetFullPath(directory) + Path.DirectorySeparatorChar);
        var cache = new FileCache();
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
            if (cache.TryRead(path[..(length + 3)], out ReadOnlyMemory<byte> compressed))
            {
                exchange.AddHeader("content-encoding"u8, "br"u8);
                exchange.RespondWith(type, compressed);
                return default;
            }
        }

        if (cache.TryRead(path[..length], out ReadOnlyMemory<byte> contents))
            exchange.RespondWith(type, contents);
        else
            Read(exchange, type, Encoding.UTF8.GetString(path[..length]));
        return default;
    }

    /// <summary>One that is not kept, or is not there.</summary>
    private static void Read(Exchange exchange, ReadOnlySpan<byte> type, string path)
    {
        if (File.Exists(path))
            exchange.RespondWith(type, File.ReadAllBytes(path));
        else
            exchange.Respond(404);
    }

    /// <summary>A name below the directory: no part of it goes up, nor starts anew.</summary>
    private static bool TryName(ReadOnlySpan<byte> path, Span<byte> into, out int length)
    {
        length = 0;
        if (path.IsEmpty || path.Length > MostName || !Exchange.TryUnescape(path, into, out length))
            return false;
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
