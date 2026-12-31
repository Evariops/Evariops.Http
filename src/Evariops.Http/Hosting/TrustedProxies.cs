using System.Net;
using System.Text;

namespace Evariops.Http.Hosting;

/// <summary>
/// The proxies that are believed when they say whom a request is of. Each adds, behind what it was told, the address that it was asked from: read from the last to the first, the first that is no proxy of ours is
/// the client. What is before it is what that client says, and may be anything.
/// </summary>
internal sealed class TrustedProxies(IReadOnlyList<IPNetwork> networks)
{
    private const int MostText = 64; // of an address and its port

    public bool Has(IPAddress address)
    {
        address = Plain(address);
        foreach (IPNetwork network in networks)
        {
            if (network.Contains(address))
                return true;
        }

        return false;
    }

    /// <summary>One of IPv4 as itself, though it was heard by an address of IPv6.</summary>
    public static IPAddress Plain(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    /// <summary>Whom the request is of, that came from the proxy <paramref name="peer"/>. As far as it can be told: the last proxy that did not say, or said what is no address, otherwise.</summary>
    /// <param name="exchange">The request.</param>
    /// <param name="peer">Where it came from.</param>
    /// <param name="count">How many of ours it went through, this one included.</param>
    public IPEndPoint ClientOf(ExchangeCore exchange, IPEndPoint peer, out int count)
    {
        IPEndPoint known = peer;
        count = 1;
        for (int i = exchange.Request.HeaderCount - 1; i >= 0; i--)
        {
            exchange.Request.GetHeader(i, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value);
            if (!Ascii.EqualsIgnoreCase(name, "x-forwarded-for"u8))
                continue;
            while (true)
            {
                int comma = value.LastIndexOf((byte)',');
                if (!TryParse(value[(comma + 1)..], out IPEndPoint? one))
                    return known;
                known = one;
                if (!Has(one.Address))
                    return known;
                count++;
                if (comma < 0)
                    break;
                value = value[..comma];
            }
        }

        return known;
    }

    /// <summary>
    /// Whether the client of the request came over TLS, by what the first of our proxies saw. Each adds what it saw itself, or puts it in the place of what it was told: of many, that proxy's is as far from the end as there
    /// are of ours. Null when none says it.
    /// </summary>
    public bool? IsHttps(ExchangeCore exchange, IPEndPoint peer)
    {
        ClientOf(exchange, peer, out int count);
        ReadOnlySpan<byte> scheme = default;
        for (int i = exchange.Request.HeaderCount - 1; i >= 0 && count > 0; i--)
        {
            exchange.Request.GetHeader(i, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value);
            if (!Ascii.EqualsIgnoreCase(name, "x-forwarded-proto"u8))
                continue;
            for (int comma = value.Length; comma >= 0 && count > 0; count--)
            {
                value = value[..comma];
                comma = value.LastIndexOf((byte)',');
                scheme = Protocol.Grammar.Trim(value[(comma + 1)..]);
            }
        }

        return Ascii.EqualsIgnoreCase(scheme, "https"u8) || Ascii.EqualsIgnoreCase(scheme, "wss"u8) ? true // some say it so of a WebSocket
            : Ascii.EqualsIgnoreCase(scheme, "http"u8) || Ascii.EqualsIgnoreCase(scheme, "ws"u8) ? false : null;
    }

    private static bool TryParse(ReadOnlySpan<byte> text, out IPEndPoint address)
    {
        Span<char> chars = stackalloc char[MostText];
        text = text.Trim(" \t"u8);
        address = null!;
        return !text.IsEmpty && text.Length <= MostText && Encoding.ASCII.TryGetChars(text, chars, out int length) && IPEndPoint.TryParse(chars[..length], out address!);
    }
}
