using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using Evariops.Http.Files;

namespace Evariops.Http;

/// <summary>
/// A response that a handler returns, when its value alone does not say it all: <c>Reply.Created($"/users/{user.Id}", user)</c>. This one has no value of its own; one that has is a <see cref="Reply{T}"/>, which either
/// may be returned as.
/// </summary>
/// <remarks>It is for the handlers whose code is generated (<see cref="Routes"/>). One that takes the <see cref="Exchange"/> alone responds by it.</remarks>
public readonly record struct Reply
{
    private enum Kind : byte
    {
        Nothing,
        Location,
        Problem,
        Html,
        File,
    }

    /// <summary>A file, and how it is sent.</summary>
    private sealed record SentFile(string Directory, string Name, string? ContentType, string? DownloadName, string? CacheControl);

    private readonly Kind _kind;
    private readonly object? _what; // where, what is wrong, the page: a text. Or a SentFile

    private Reply(int status, Kind kind = Kind.Nothing, object? what = null)
    {
        (Status, _kind, _what) = (status, kind, what);
    }

    /// <summary>The status of the response, or 0 when it does not say: it is that of the exchange then.</summary>
    public int Status { get; }

    /// <summary>Where what was made is, or where to go.</summary>
    public string? Location => _kind == Kind.Location ? (string?)_what : null;

    /// <summary>What is wrong with the request.</summary>
    public string? Detail => _kind == Kind.Problem ? (string?)_what : null;

    /// <summary>A 200, and a value.</summary>
    /// <typeparam name="T">What it is: whatever a handler may return.</typeparam>
    /// <param name="value">The value. One that is an interface, as an <see cref="IEnumerable{T}"/>, has to come by here: C# makes no reply of it by itself.</param>
    public static Reply<T> Ok<T>(T value) => new(new Reply(200), value);

    /// <summary>A 201: something was made.</summary>
    /// <param name="location">Where it is: a URI, or a path of this site, as <c>/users/1</c>. What none can have, as a space or a letter with an accent, is escaped.</param>
    public static Reply Created(string location) => new(201, Kind.Location, Checked(location));

    /// <summary>A 201: something was made, and this is it.</summary>
    /// <typeparam name="T">What it is: whatever a handler may return.</typeparam>
    /// <param name="location">Where it is, as for <see cref="Created(string)"/>.</param>
    /// <param name="value">What was made.</param>
    public static Reply<T> Created<T>(string location, T value) => new(Created(location), value);

    /// <summary>A 204: it is done, and there is nothing to say.</summary>
    public static Reply NoContent() => new(204);

    /// <summary>A 404: there is nothing there.</summary>
    public static Reply NotFound() => new(404);

    /// <summary>Has the client go to another path of this site. It leads nowhere else, whatever it was made of: a client that has a say in it sends nobody to a site of its own.</summary>
    /// <param name="path">The path, which begins with a slash, and its query if it has one: <c>/users/1</c>. What none can have, as a space or a letter with an accent, is escaped.</param>
    /// <param name="status">302, or 301 for good. After these, a browser forgets the body of a POST, and asks by GET: 303 says so, and 307 and 308 that it is not to.</param>
    /// <exception cref="ArgumentException">It is no path of this site. <see cref="RedirectElsewhere"/> leads to others.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The status is none of those.</exception>
    public static Reply Redirect(string path, int status = 302)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return path[0] == '/' && !path.StartsWith("//", StringComparison.Ordinal) ? new(CheckRedirect(status), Kind.Location, path)
            : throw new ArgumentException("This is no path of this site: one begins with a slash, and no more than one. RedirectElsewhere leads to another site.", nameof(path));
    }

    /// <summary>Has the client go to another site, or to another application. Who has a say in where that is sends others there in your name: it is for you to choose, or to look for among those that you know.</summary>
    /// <param name="uri">The whole URI, with its scheme: <c>https://login.example/?client=1</c>. What none can have is escaped.</param>
    /// <param name="status">As for <see cref="Redirect"/>.</param>
    /// <exception cref="ArgumentException">It has no scheme. <see cref="Redirect"/> leads to the paths of this site.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The status is none of those that have a client go elsewhere.</exception>
    public static Reply RedirectElsewhere(string uri, int status = 302)
    {
        ArgumentException.ThrowIfNullOrEmpty(uri);
        int colon = uri.IndexOf(':');
        return colon > 0 && Uri.CheckSchemeName(uri[..colon]) ? new(CheckRedirect(status), Kind.Location, uri)
            : throw new ArgumentException("This is no whole URI: one begins with its scheme, as https://. Redirect leads to the paths of this site.", nameof(uri));
    }

    private static int CheckRedirect(int status) => status is 301 or 302 or 303 or 307 or 308 ? status
        : throw new ArgumentOutOfRangeException(nameof(status), status, "A client goes elsewhere by 301, 302, 303, 307 or 308.");

    /// <summary>A problem that the client is told of, in JSON (<see cref="HttpResponse.Problem"/>).</summary>
    /// <param name="status">The status, that of an error: 400 to 599.</param>
    /// <param name="detail">What is wrong with this request.</param>
    /// <exception cref="ArgumentOutOfRangeException">The status is that of no error.</exception>
    public static Reply Problem(int status, string detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        CheckError(status);
        return new(status, Kind.Problem, detail);
    }

    /// <summary>A page of HTML.</summary>
    /// <param name="html">The page. What a client has had a say in is to be encoded before it is put there (<see cref="System.Net.WebUtility.HtmlEncode(string)"/>): it could be a script, which the browsers of others would run.</param>
    /// <param name="status">200, or that of an error whose page this is.</param>
    /// <exception cref="ArgumentOutOfRangeException">No response ends with that, or has a body with it.</exception>
    public static Reply Html(string html, int status = 200)
    {
        ArgumentNullException.ThrowIfNull(html);
        CheckBody(status);
        return new(status, Kind.Html, html);
    }

    /// <summary>A file, as <see cref="HttpResponse.SendFileAsync"/> sends it: whole, in part or not at all, by what the client has of it already. A 404 when there is none.</summary>
    /// <param name="directory">The directory that it is in, or below: <c>new DirectoryInfo("/srv/invoices")</c>. Nothing outside of it is sent, but what a link in it names.</param>
    /// <param name="name">Its name there, <c>7.pdf</c> or <c>2026/7.pdf</c>, which a client may have a say in: one that leads elsewhere, as <c>../secret</c> or <c>/etc/passwd</c>, is that of no file.</param>
    /// <param name="contentType">What it is, <c>application/pdf</c>. By default, what the end of its name says.</param>
    /// <param name="downloadName">The name by which a browser is to save it, rather than show it. It may have any letter.</param>
    /// <param name="cacheControl">How long a client may go on with it, as <c>cache-control</c> says it. By default it asks each time whether the file has changed. With null nothing is said.</param>
    public static Reply File(DirectoryInfo directory, string name, string? contentType = null, string? downloadName = null, string? cacheControl = "no-cache")
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(name);
        return new(200, Kind.File, new SentFile(directory.FullName, name, contentType, downloadName, cacheControl));
    }

    /// <summary>Any status, and nothing else.</summary>
    /// <param name="status">The status, from 200 to 599.</param>
    /// <exception cref="ArgumentOutOfRangeException">No response ends with that.</exception>
    public static Reply Of(int status)
    {
        Check(status);
        return new(status);
    }

    /// <summary>Any status, and a value.</summary>
    /// <typeparam name="T">What it is: whatever a handler may return.</typeparam>
    /// <param name="status">The status, from 200 to 599, but for 204, 205 and 304, which have no body.</param>
    /// <param name="value">The value.</param>
    /// <exception cref="ArgumentOutOfRangeException">No response ends with that, or has a body with it.</exception>
    public static Reply<T> Of<T>(int status, T value)
    {
        CheckBody(status);
        return new(Of(status), value);
    }

    private static void CheckBody(int status)
    {
        Check(status);
        if (status is 204 or 205 or 304)
            throw new ArgumentOutOfRangeException(nameof(status), status, "A response of this status has no body.");
    }

    private static void Check(int status)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(status, 200);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(status, 599);
    }

    internal static void CheckError(int status)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(status, 400);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(status, 599);
    }

    private static string Checked(string location)
    {
        ArgumentException.ThrowIfNullOrEmpty(location);
        return location;
    }

    /// <summary>Gives the response. For generated code.</summary>
    /// <param name="exchange">What it is the response of.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public ValueTask SendAsync(Exchange exchange)
    {
        switch (_kind)
        {
            case Kind.Problem:
                exchange.Response.Problem(Status, (string)_what!);
                break;
            case Kind.Html:
                Begin(exchange.Core);
                exchange.Response.Html((string)_what!);
                break;
            case Kind.File:
                var file = (SentFile)_what!;
                Begin(exchange.Core);
                return StaticFiles.SendAsync(exchange.Core, file.Directory, file.Name, file.ContentType, file.DownloadName, file.CacheControl);
            default:
                if (Status == 0)
                    break; // it says nothing, as a handler that returns nothing
                Begin(exchange.Core);
                exchange.Response.SendStatus(Status);
                break;
        }

        return default;
    }

    /// <summary>All but the value.</summary>
    internal void Begin(ExchangeCore exchange)
    {
        if (Status == 0)
            return;
        exchange.CheckNotStarted();
        exchange.Status = Status;
        if (Location is { } location)
            exchange.AddLocation(location);
    }
}

/// <summary>
/// A response that a handler returns, and its value if it has one. A value is one by itself, and so is a <see cref="Reply"/>, once the handler says what it returns:
/// <c>Reply&lt;User> (int id) => users.TryGetValue(id, out var user) ? user : Reply.Problem(404, "This user has left.")</c>.
/// </summary>
/// <typeparam name="T">What the value is: whatever a handler may return. A null is what it is there: a 404 for a <c>Reply&lt;User?></c>, and a failure for a <c>Reply&lt;User></c>.</typeparam>
public readonly record struct Reply<T>
{
    private readonly Reply _reply;
    private readonly bool _hasNoValue;

    internal Reply(Reply reply, T value)
    {
        _reply = reply;
        Value = value;
    }

    private Reply(Reply reply)
    {
        _reply = reply;
        _hasNoValue = true;
    }

    /// <inheritdoc cref="Reply.Status"/>
    public int Status => _reply.Status;

    /// <inheritdoc cref="Reply.Location"/>
    public string? Location => _reply.Location;

    /// <inheritdoc cref="Reply.Detail"/>
    public string? Detail => _reply.Detail;

    /// <summary>The value, if it has one.</summary>
    public T? Value { get; }

    /// <summary>A value, with the status of the exchange: 200, unless its handler has set another.</summary>
    /// <param name="value">The value.</param>
    public static implicit operator Reply<T>(T value) => new(default, value);

    /// <summary>A response that has no value.</summary>
    /// <param name="reply">The response.</param>
    public static implicit operator Reply<T>(Reply reply) => new(reply);

    /// <summary>Gives the response, but for its value. For generated code.</summary>
    /// <param name="exchange">What it is the response of.</param>
    /// <param name="value">The value, which is still to be sent.</param>
    /// <param name="sent">Over once the response was given, when it has no value.</param>
    /// <returns>False when it has none.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public bool TryBegin(Exchange exchange, [MaybeNullWhen(false)] out T value, out ValueTask sent)
    {
        value = Value!;
        sent = default;
        if (_hasNoValue)
            sent = _reply.SendAsync(exchange);
        else if (value is not null) // that there is nothing there is another response
            _reply.Begin(exchange.Core);
        return !_hasNoValue;
    }
}
