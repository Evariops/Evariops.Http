using System.Text;

namespace Evariops.Http.Tls;

/// <summary>
/// What the clients of an endpoint may agree on: who the server is, by certificates of its hosts and of its profiles, and the protocols above, the best first. A client
/// gets the best profile that it has (<see cref="TlsProfile"/>), whatever it would rather have, unless its host has another alone.
/// </summary>
internal sealed class TlsOffer
{
    /// <param name="certificates">Who the server is, in any order of profiles. The first of a profile is for clients whose host is of none.</param>
    /// <param name="protocols">The protocols above (RFC 7301).</param>
    /// <param name="cryptography">By whose algorithms, or null: those of .NET.</param>
    public TlsOffer(TlsCertificate[] certificates, byte[][] protocols, TlsCryptography? cryptography = null)
    {
        Cryptography = cryptography ?? TlsCryptography.DotNet;
        Certificates = [.. certificates.OrderBy(static c => c.Profile.Rank)];
        Profiles = [.. Certificates.Select(static c => c.Profile).Distinct()];
        Protocols = protocols;
    }

    /// <summary>Those of the best profile first, and then as they were given.</summary>
    public TlsCertificate[] Certificates { get; }

    /// <summary>Those that the certificates are of, the best first.</summary>
    public TlsProfile[] Profiles { get; }

    public byte[][] Protocols { get; }

    public TlsCryptography Cryptography { get; }

    /// <param name="certificates">Who the server is.</param>
    /// <param name="cryptography">By whose algorithms.</param>
    /// <param name="protocol">The one protocol above, or null: the versions of HTTP that the certificates offer.</param>
    /// <exception cref="ArgumentException">There is none, one that no client would get, or they do not offer the same versions of HTTP.</exception>
    public static TlsOffer Of(IReadOnlyList<TlsCertificate> certificates, TlsCryptography cryptography, byte[]? protocol = null)
    {
        ArgumentNullException.ThrowIfNull(certificates);
        foreach (TlsCertificate one in certificates)
            ArgumentNullException.ThrowIfNull(one, nameof(certificates));
        if (certificates.Count == 0)
            throw new ArgumentException("TLS takes a certificate.", nameof(certificates));
        if (certificates.Count > 1 && certificates.GroupBy(static c => c.Profile).Any(HasOneOfNobody))
            throw new ArgumentException("No client would get one of the certificates: others of its profile, before it, are of all its hosts.", nameof(certificates));
        if (protocol is not null)
            return new TlsOffer([.. certificates], [protocol], cryptography);
        if (certificates.DistinctBy(static c => c.OffersHttp2).Count() != 1)
            throw new ArgumentException("The certificates of an endpoint offer the same versions of HTTP.", nameof(certificates));
        return new TlsOffer([.. certificates], certificates[0].OffersHttp2 ? ["h2"u8.ToArray(), "http/1.1"u8.ToArray()] : ["http/1.1"u8.ToArray()], cryptography);
    }

    /// <summary>Whether one of these, that are of one profile, is of no host that those before it are not of: it would be chosen for none.</summary>
    private static bool HasOneOfNobody(IEnumerable<TlsCertificate> ofOneProfile)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool isFirst = true;
        foreach (TlsCertificate one in ofOneProfile)
        {
            int before = hosts.Count;
            hosts.UnionWith(one.Identity.Hosts.Select(Encoding.ASCII.GetString));
            if (hosts.Count == before && !isFirst)
                return true;
            isFirst = false;
        }

        return false;
    }

    /// <summary>
    /// Who the server is for a client. A certificate of its host goes before any other, and then one of a better profile, and then one that names the host before one that has a star for it.
    /// When none is of the host, or the client names none, it gets the first: whether that will do is the client's to say.
    /// </summary>
    /// <param name="host">The host that the client asks for, or nothing.</param>
    /// <param name="has">The profiles that the client has all of (<see cref="TlsProfile.Bit"/>).</param>
    /// <returns>Null when the server has nothing for its profiles.</returns>
    public ServerIdentity? Find(ReadOnlySpan<byte> host, uint has)
    {
        ServerIdentity? best = null;
        HostMatch match = HostMatch.None;
        foreach (TlsCertificate certificate in Certificates)
        {
            ServerIdentity one = certificate.Identity;
            if ((has & one.Profile.Bit) == 0)
                continue;
            if (match != HostMatch.None && one.Profile != best!.Profile)
                break; // the best come first
            HostMatch its = one.Matches(host);
            if (best is null || its > match)
                (best, match) = (one, its);
            if (match == HostMatch.Exact)
                break;
        }

        return best;
    }

    /// <summary>Whether connections can agree on all of it here.</summary>
    /// <exception cref="PlatformNotSupportedException">They cannot.</exception>
    public void ThrowUnlessSupported()
    {
        if (!Array.TrueForAll(Certificates, c => Cryptography.Supports(c.Profile)))
            throw new PlatformNotSupportedException(Cryptography.Lacks);
    }
}
