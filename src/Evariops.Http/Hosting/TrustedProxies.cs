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
    public IPEndPoint ClientOf(Exchange exchange, IPEndPoint peer)
    {
        IPEndPoint known = peer;
        for (int i = exchange.HeaderCount - 1; i >= 0; i--)
        {
            exchange.GetHeader(i, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value);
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
                if (comma < 0)
                    break;
                value = value[..comma];
            }
        }

        return known;
    }

    private static bool TryParse(ReadOnlySpan<byte> text, out IPEndPoint address)
    {
        Span<char> chars = stackalloc char[MostText];
        text = text.Trim(" \t"u8);
        address = null!;
        return !text.IsEmpty && text.Length <= MostText && Encoding.ASCII.TryGetChars(text, chars, out int length) && IPEndPoint.TryParse(chars[..length], out address!);
    }
}
