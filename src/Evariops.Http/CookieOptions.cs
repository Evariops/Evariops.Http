using System.Buffers;
using System.Globalization;
using System.Text;
using Evariops.Http.Protocol;

namespace Evariops.Http;

/// <summary>Whether a browser sends a cookie with what the pages of other sites have it ask.</summary>
public enum SameSiteMode
{
    /// <summary>Always. Only one that is <see cref="CookieOptions.Secure"/> may, and what it does is to be guarded otherwise.</summary>
    None,

    /// <summary>When somebody follows a link to here, and not with the forms, the images and the scripts of other sites.</summary>
    Lax,

    /// <summary>Never: who follows a link to here comes without it.</summary>
    Strict,
}

/// <summary>
/// To whom a browser gives a cookie back, and for how long (<see cref="HttpResponse.AddCookie"/>). By default it is as closed as a session wants it: over TLS alone, unseen by scripts, not sent for other sites, and forgotten
/// with the browser. One of these may be made once and used for all the cookies that are alike.
/// </summary>
public sealed class CookieOptions
{
    internal static readonly CookieOptions Default = new();

    private static readonly SearchValues<char> s_ofHosts = SearchValues.Create("-.0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz");

    private readonly string _path = "/";
    private readonly string? _domain;
    private byte[]? _written;

    /// <summary>What the paths begin with that it is for: <c>/</c>, all of them, by default.</summary>
    /// <exception cref="ArgumentException">It does not begin with a slash, or no cookie can have it.</exception>
    public string Path
    {
        get => _path;
        init => _path = value is ['/', ..] && Ascii.IsValid(value) && !value.Contains(';') && Grammar.IsWholeValue(Encoding.ASCII.GetBytes(value)) ? value
            : throw new ArgumentException("The path of a cookie begins with a slash, and has neither a semicolon nor what is not in ASCII.", nameof(Path));
    }

    /// <summary>The domain whose hosts all get it, <c>example.com</c>. Null, the default: the one host that gave it, which is safer.</summary>
    /// <exception cref="ArgumentException">It is no name of a host.</exception>
    public string? Domain
    {
        get => _domain;
        init => _domain = value is null || (value.Length > 0 && !value.AsSpan().ContainsAnyExcept(s_ofHosts)) ? value
            : throw new ArgumentException("The domain of a cookie is the name of a host.", nameof(Domain));
    }

    /// <summary>For how long the browser keeps it. Null, the default: until it is closed.</summary>
    public TimeSpan? MaxAge { get; init; }

    /// <summary>Whether it is sent over TLS alone: true, unless it is told otherwise. In clear a browser takes such a cookie from <c>localhost</c>, and from nowhere else.</summary>
    public bool Secure { get; init; } = true;

    /// <summary>Whether the scripts of the page are kept from it: true, unless it is told otherwise. One that slipped in could send it elsewhere.</summary>
    public bool HttpOnly { get; init; } = true;

    /// <summary>Whether it is sent with what the pages of other sites ask: <see cref="SameSiteMode.Lax"/>, unless it is told otherwise.</summary>
    public SameSiteMode SameSite { get; init; } = SameSiteMode.Lax;

    /// <summary>All that is behind the value, but for its age.</summary>
    /// <exception cref="ArgumentException">No browser would take it.</exception>
    internal ReadOnlySpan<byte> Written => _written ??= Write();

    private byte[] Write()
    {
        if (SameSite == SameSiteMode.None && !Secure)
            throw new ArgumentException("A browser takes a cookie for other sites (SameSite = None) only if it is Secure.");
        var text = new StringBuilder("; path=").Append(_path);
        if (_domain is not null)
            text.Append("; domain=").Append(_domain);
        if (Secure)
            text.Append("; secure");
        if (HttpOnly)
            text.Append("; httponly");
        return Encoding.ASCII.GetBytes(text.Append("; samesite=").Append(SameSite switch { SameSiteMode.None => "none", SameSiteMode.Lax => "lax", _ => "strict" }).ToString());
    }

    /// <summary>The whole field.</summary>
    /// <exception cref="ArgumentException">No browser would take it.</exception>
    internal byte[] Write(string name, string value, bool isDeleted)
    {
        const int Most = 4096; // of a name and its value (RFC 6265bis, 5.6)
        byte[] itsName = Encoding.UTF8.GetBytes(name), itsValue = Encoding.UTF8.GetBytes(value);
        if (!Grammar.IsToken(itsName))
            throw new ArgumentException("This is no name of a cookie.", nameof(name));
        if (name.StartsWith("__Host-", StringComparison.OrdinalIgnoreCase) && !(Secure && _domain is null && _path == "/"))
            throw new ArgumentException("A browser takes a cookie of this name only if it is Secure, of the path '/' and of no domain.", nameof(name));
        if (name.StartsWith("__Secure-", StringComparison.OrdinalIgnoreCase) && !Secure)
            throw new ArgumentException("A browser takes a cookie of this name only if it is Secure.", nameof(name));
        var into = new ArrayBufferWriter<byte>(itsName.Length + itsValue.Length + Written.Length + 32);
        into.Write(itsName);
        into.Write("="u8);
        into.Advance(UriText.WriteCookie(itsValue, into.GetSpan(itsValue.Length * 3)));
        if (into.WrittenCount - 1 > Most)
            throw new ArgumentException($"A browser takes no cookie of more than {Most} bytes.", nameof(value));
        if (isDeleted)
            into.Write("; max-age=0"u8);
        else if (MaxAge is { } age)
            into.Write(Encoding.ASCII.GetBytes("; max-age=" + ((long)age.TotalSeconds).ToString(CultureInfo.InvariantCulture)));
        into.Write(Written);
        return into.WrittenSpan.ToArray();
    }
}
