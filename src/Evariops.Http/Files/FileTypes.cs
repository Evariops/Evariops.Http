namespace Evariops.Http.Files;

/// <summary>What a file is, by the end of its name: those that browsers and players know what to do with. The names are those that IANA registers, or those that browsers go by.</summary>
internal static class FileTypes
{
    private const int Longest = 11; // webmanifest

    /// <summary>The type of a file, whatever the case of its name. One that is not known is bytes, that a browser saves.</summary>
    /// <param name="path">Its path, or its name alone.</param>
    public static ReadOnlySpan<byte> Of(ReadOnlySpan<byte> path)
    {
        ReadOnlySpan<byte> extension = path[(path.LastIndexOf((byte)'.') + 1)..];
        if (extension.Length is 0 or > Longest || extension.Length == path.Length)
            return Unknown;
        Span<char> name = stackalloc char[Longest];
        for (int i = 0; i < extension.Length; i++)
            name[i] = char.ToLowerInvariant((char)extension[i]);
        return (ReadOnlySpan<char>)name[..extension.Length] switch
        {
            "html" or "htm" => "text/html; charset=utf-8"u8,
            "css" => "text/css"u8,
            "js" or "mjs" => "text/javascript"u8,
            "json" or "map" => "application/json"u8,
            "wasm" => "application/wasm"u8,
            "webmanifest" => "application/manifest+json"u8,
            "txt" => "text/plain"u8,
            "md" => "text/markdown"u8,
            "csv" => "text/csv"u8,
            "xml" => "text/xml"u8,
            "xhtml" => "application/xhtml+xml"u8,
            "ics" => "text/calendar"u8,
            "pdf" => "application/pdf"u8,
            "zip" => "application/zip"u8,
            "gz" => "application/gzip"u8,

            "svg" => "image/svg+xml"u8,
            "png" => "image/png"u8,
            "apng" => "image/apng"u8,
            "jpg" or "jpeg" => "image/jpeg"u8,
            "webp" => "image/webp"u8,
            "avif" => "image/avif"u8,
            "gif" => "image/gif"u8,
            "ico" => "image/x-icon"u8,
            "bmp" => "image/bmp"u8,
            "tif" or "tiff" => "image/tiff"u8,

            "woff2" => "font/woff2"u8,
            "woff" => "font/woff"u8,
            "ttf" => "font/ttf"u8,
            "otf" => "font/otf"u8,

            "mp4" or "m4v" => "video/mp4"u8,
            "webm" => "video/webm"u8,
            "ogv" => "video/ogg"u8,
            "mov" => "video/quicktime"u8,
            "vtt" => "text/vtt"u8, // subtitles
            "m3u8" => "application/vnd.apple.mpegurl"u8, // the pieces of a video, that a player asks for one after the other
            "ts" => "video/mp2t"u8,
            "mpd" => "application/dash+xml"u8,

            "mp3" => "audio/mpeg"u8,
            "m4a" => "audio/mp4"u8,
            "aac" => "audio/aac"u8,
            "ogg" or "oga" or "opus" => "audio/ogg"u8,
            "weba" => "audio/webm"u8,
            "flac" => "audio/flac"u8,
            "wav" => "audio/wav"u8,

            _ => Unknown,
        };
    }

    private static ReadOnlySpan<byte> Unknown => "application/octet-stream"u8;
}
