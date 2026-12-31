using System.Buffers.Text;
using System.Collections;
using System.Globalization;
using System.Text;

namespace Evariops.Http.Hosting;

/// <summary>
/// A request in the log, as ASP.NET Core has it there: a line when it starts, and another once it has its response. The words, the names of what they are made of and the scope around them are the same, for what
/// reads the logs of the one to read those of the other.
/// </summary>
/// <remarks>But for a path with a line end in it, or a sequence that a terminal obeys, escaped as it came: ASP.NET Core writes these as what they stand for, and a client could write lines of its own.</remarks>
internal sealed class RequestLog
{
    /// <summary>The numbers of these lines, which are those of ASP.NET Core too.</summary>
    public const int Started = 1, Finished = 2;

    private const int ClientClosedRequest = 499; // which is of no RFC: what ASP.NET Core and nginx write of a client that has left before its response

    private readonly string _protocol, _method, _scheme, _host, _path, _query;
    private string? _sentType;
    private long? _sentLength;

    /// <param name="exchange">The request, whose head is there.</param>
    /// <param name="scheme">How it came: <c>http</c> or <c>https</c>.</param>
    public RequestLog(ExchangeCore exchange, string scheme)
    {
        string path = Encoding.ASCII.GetString(exchange.Path);
        _protocol = exchange.Version is { Major: 1 } one ? one.Minor == 0 ? "HTTP/1.0" : "HTTP/1.1" : exchange.Version.Major == 2 ? "HTTP/2" : "HTTP/3";
        _method = exchange.UnknownVerb ?? exchange.Verb.ToString().ToUpperInvariant();
        _scheme = scheme;
        _host = Encoding.ASCII.GetString(exchange.Authority);
        _path = Readable(path);
        _query = exchange.Query.IsEmpty ? "" : "?" + Encoding.ASCII.GetString(exchange.Query);
        string connection = exchange.Watch.Id, id = exchange.Watch.NextRequestId();
        Scope = new Line($"ConnectionId:{connection} RequestPath:{path} RequestId:{id}", new("ConnectionId", connection), new("RequestPath", path), new("RequestId", id));
    }

    /// <summary>What the two lines are within, and those that the handler logs by the same factory of loggers.</summary>
    public Line Scope { get; }

    /// <summary>The head of the response leaves.</summary>
    /// <param name="contentType">Its type, or nothing.</param>
    /// <param name="length">The length that it tells, or -1.</param>
    public void Sends(ReadOnlySpan<byte> contentType, long length)
    {
        _sentType = contentType.IsEmpty ? null : Encoding.ASCII.GetString(contentType);
        _sentLength = length < 0 ? null : length;
    }

    public Line Starts(ExchangeCore exchange)
    {
        string? type = exchange.TryGetHeader("content-type"u8, out ReadOnlySpan<byte> told) && !told.IsEmpty ? Encoding.ASCII.GetString(told) : null;
        long? length = exchange.TryGetHeader("content-length"u8, out told) && Utf8Parser.TryParse(told, out long some, out int used) && used == told.Length ? some : null; // not 0, when it is not told
        return new Line(string.Create(CultureInfo.InvariantCulture, $"Request starting {_protocol} {_method} {_scheme}://{_host}{_path}{_query} - {InOne(type)} {Told(length)}"),
            new("Protocol", _protocol), new("Method", _method), new("ContentType", type), new("ContentLength", length), new("Scheme", _scheme), new("Host", _host), new("PathBase", ""), new("Path", _path), new("QueryString", _query),
            new("{OriginalFormat}", "Request starting {Protocol} {Method} {Scheme}://{Host}{PathBase}{Path}{QueryString} - {ContentType} {ContentLength}"));
    }

    public Line Ends(ExchangeCore exchange, Exception? error, TimeSpan elapsed)
    {
        int status = exchange.Status;
        if (error is ClientGoneException && (!exchange.HasStarted || status == 500)) // a 500 that nobody gets
            (status, _sentType, _sentLength) = (ClientClosedRequest, null, null);
        double milliseconds = elapsed.TotalMilliseconds;
        return new Line(string.Create(CultureInfo.InvariantCulture, $"Request finished {_protocol} {_method} {_scheme}://{_host}{_path}{_query} - {status} {Told(_sentLength)} {InOne(_sentType)} {milliseconds:F4}ms"),
            new("ElapsedMilliseconds", milliseconds), new("StatusCode", status), new("ContentType", _sentType), new("ContentLength", _sentLength), new("Protocol", _protocol), new("Method", _method), new("Scheme", _scheme),
            new("Host", _host), new("PathBase", ""), new("Path", _path), new("QueryString", _query),
            new("{OriginalFormat}", "Request finished {Protocol} {Method} {Scheme}://{Host}{PathBase}{Path}{QueryString} - {StatusCode} {ContentLength} {ContentType} {ElapsedMilliseconds}ms"));
    }

    private static string Told(long? length) => length?.ToString(CultureInfo.InvariantCulture) ?? "-";

    /// <summary>A type has no space in the line, whose parts these separate.</summary>
    private static string InOne(string? type) => type?.Replace(' ', '+') ?? "-";

    /// <summary>A path without its escapes, but for that of a slash, which is part of a name. As it is, when it has something that is not to be seen but obeyed.</summary>
    private static string Readable(string path)
    {
        if (!path.Contains('%'))
            return path;
        string text = string.Join("%2F", path.Split("%2F").Select(Uri.UnescapeDataString));
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return path;
        }

        return text;
    }

    /// <summary>A text, and what it is made of, by its names.</summary>
    internal sealed class Line(string text, params KeyValuePair<string, object?>[] parts) : IReadOnlyList<KeyValuePair<string, object?>>
    {
        public int Count => parts.Length;

        public KeyValuePair<string, object?> this[int index] => parts[index];

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => parts.AsEnumerable().GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() => text;
    }
}
