using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Evariops.Http.Hosting;

/// <summary>Where a URL says to listen: <c>http://localhost:8080</c>, <c>https://*</c>, <c>http://[::1]:8080</c>.</summary>
/// <param name="IsHttps">Whether it is over TLS.</param>
/// <param name="Addresses">
/// The addresses. <c>localhost</c> has two, for clients try both: were one left, another program of the machine could take it, and what they say. The second is to be done without where the machine has no IPv6.
/// </param>
internal readonly record struct ListenUrl(bool IsHttps, IPEndPoint[] Addresses)
{
    /// <exception cref="ArgumentException">It does not say where to listen.</exception>
    public static ListenUrl Parse(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        bool isHttps = url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        if (!isHttps && !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            throw Wrong(url, "it begins with http:// or https://");
        ReadOnlySpan<char> rest = url.AsSpan(isHttps ? 8 : 7);
        if (rest.EndsWith('/'))
            rest = rest[..^1];
        if (rest.ContainsAny("/?#"))
            throw Wrong(url, "it has no path, which is for routes to say");
        int colon = rest.LastIndexOf(':');
        if (rest.EndsWith(']'))
            colon = -1; // it is of the address
        int port = isHttps ? 443 : 80;
        if (colon >= 0 && (!int.TryParse(rest[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port) || port > IPEndPoint.MaxPort))
            throw Wrong(url, "its port is a number up to 65535");
        ReadOnlySpan<char> host = colon < 0 ? rest : rest[..colon];
        if (host is "*" or "+")
            return new(isHttps, [new IPEndPoint(Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any, port)]);
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return port == 0 ? throw Wrong(url, "localhost is two addresses, which the system would give two ports: 127.0.0.1 is one")
                : new(isHttps, Socket.OSSupportsIPv6 ? [new IPEndPoint(IPAddress.Loopback, port), new IPEndPoint(IPAddress.IPv6Loopback, port)] : [new IPEndPoint(IPAddress.Loopback, port)]);
        return new(isHttps, [new IPEndPoint(AddressOf(host) ?? throw Wrong(url, "its host is localhost, an address of this machine, or * for all of them"), port)]);
    }

    private static IPAddress? AddressOf(ReadOnlySpan<char> host)
    {
        if (host is ['[', .. var inside, ']'])
            return IPAddress.TryParse(inside, out IPAddress? six) && six.AddressFamily == AddressFamily.InterNetworkV6 ? six : null;
        return IPAddress.TryParse(host, out IPAddress? four) && four.AddressFamily == AddressFamily.InterNetwork && host.SequenceEqual(four.ToString()) ? four : null; // "8080" would be 0.0.31.144
    }

    private static ArgumentException Wrong(string url, string why) => new($"'{url}' does not say where to listen: {why}.", nameof(url));
}
