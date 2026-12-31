using System.Text;

namespace Evariops.Http.Tls;

/// <summary>
/// What the clients of an endpoint may agree on: the key exchanges that it names, who the server is, by certificates of its hosts, and the protocols above, the best first. A client gets the best key exchange that it has,
/// whatever it would rather have, and a certificate of its host that it takes (<see cref="Find"/>).
/// </summary>
internal sealed class TlsOffer
{
    /// <param name="keyExchanges">Those that clients may have.</param>
    /// <param name="certificates">Who the server is, in any order. The first of a signature is for clients whose host is of none.</param>
    /// <param name="protocols">The protocols above (RFC 7301).</param>
    /// <param name="cryptography">By whose algorithms.</param>
    public TlsOffer(TlsKeyExchanges keyExchanges, TlsCertificate[] certificates, byte[][] protocols, TlsCryptography cryptography)
    {
        KeyExchanges = keyExchanges;
        Groups = TlsGroup.Of(keyExchanges);
        Cryptography = cryptography;
        Certificates = [.. certificates.OrderBy(static c => c.Signature.Rank)];
        _forMost = [.. Certificates.OrderBy(static c => c.Signature == TlsSignature.MLDsa87)];
        Signatures = [.. Certificates.Select(static c => c.Signature).Distinct()];
        Protocols = protocols;
    }

    public TlsKeyExchanges KeyExchanges { get; }

    /// <summary>The same, the best first.</summary>
    public TlsGroup[] Groups { get; }

    /// <summary>Those that sign best first, and then as they were given.</summary>
    public TlsCertificate[] Certificates { get; }

    private readonly TlsCertificate[] _forMost; // the same, those of ML-DSA last

    /// <summary>How they sign, the best first.</summary>
    public TlsSignature[] Signatures { get; }

    public byte[][] Protocols { get; }

    public TlsCryptography Cryptography { get; }

    /// <param name="keyExchanges">Those that clients may have.</param>
    /// <param name="certificates">Who the server is.</param>
    /// <param name="cryptography">By whose algorithms.</param>
    /// <param name="protocol">The one protocol above, or null: the versions of HTTP that the certificates offer.</param>
    /// <exception cref="ArgumentException">There is no key exchange or no certificate, one that no client would get, or they do not offer the same versions of HTTP.</exception>
    public static TlsOffer Of(TlsKeyExchanges keyExchanges, IReadOnlyList<TlsCertificate> certificates, TlsCryptography cryptography, byte[]? protocol = null)
    {
        ArgumentNullException.ThrowIfNull(certificates);
        foreach (TlsCertificate one in certificates)
            ArgumentNullException.ThrowIfNull(one, nameof(certificates));
        if (keyExchanges == 0 || (keyExchanges & ~TlsGroup.All) != 0)
            throw new ArgumentOutOfRangeException(nameof(keyExchanges), keyExchanges, "TLS takes a key exchange, or several: TlsKeyExchanges.X25519MLKem768 is that of browsers.");
        if (certificates.Count == 0)
            throw new ArgumentException("TLS takes a certificate.", nameof(certificates));
        if (certificates.Count > 1 && certificates.GroupBy(static c => c.Signature).Any(HasOneOfNobody))
            throw new ArgumentException("No client would get one of the certificates: others that sign as it does, before it, are of all its hosts.", nameof(certificates));
        if (protocol is not null)
            return new TlsOffer(keyExchanges, [.. certificates], [protocol], cryptography);
        if (certificates.DistinctBy(static c => c.OffersHttp2).Count() != 1)
            throw new ArgumentException("The certificates of an endpoint offer the same versions of HTTP.", nameof(certificates));
        return new TlsOffer(keyExchanges, [.. certificates], certificates[0].OffersHttp2 ? ["h2"u8.ToArray(), "http/1.1"u8.ToArray()] : ["http/1.1"u8.ToArray()], cryptography);
    }

    /// <summary>Whether one of these, that sign alike, is of no host that those before it are not of: it would be chosen for none.</summary>
    private static bool HasOneOfNobody(IEnumerable<TlsCertificate> alike)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool isFirst = true;
        foreach (TlsCertificate one in alike)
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
    /// Who the server is for a client. A certificate of its host goes before any other, and then one that signs better, and then one that names the host before one that has a star for it. When none is of the host, or the
    /// client names none, it gets the first: whether that will do is the client's to say.
    /// </summary>
    /// <remarks>
    /// One of ML-DSA is the best for who exchanges keys by <c>MLKEM1024</c>, and the last for the others: whatever is built on OpenSSL 3.5, as curl, says that it takes such a signature, and trusts nobody who gives such a
    /// certificate. A client that is set up for one has that key exchange too, or takes nothing else.
    /// </remarks>
    /// <param name="host">The host that the client asks for, or nothing.</param>
    /// <param name="has">The signatures that the client takes (<see cref="TlsSignature.Bit"/>).</param>
    /// <param name="group">The key exchange that it has with the server.</param>
    /// <returns>Null when the server has none that it takes.</returns>
    public ServerIdentity? Find(ReadOnlySpan<byte> host, uint has, TlsGroup group)
    {
        ServerIdentity? best = null;
        HostMatch match = HostMatch.None;
        foreach (TlsCertificate certificate in group == TlsGroup.MlKem1024 ? Certificates : _forMost)
        {
            ServerIdentity one = certificate.Identity;
            if ((has & one.Signature.Bit) == 0)
                continue;
            if (match != HostMatch.None && one.Signature != best!.Signature)
                break; // the best come first
            HostMatch its = one.Matches(host);
            if (best is null || its > match)
                (best, match) = (one, its);
            if (match == HostMatch.Exact)
                break;
        }

        return best;
    }

    /// <summary>Whether all of the key exchanges are to be had here: one that is not is told of, rather than left out. How the certificates sign was seen as they were read.</summary>
    /// <exception cref="PlatformNotSupportedException">One is not.</exception>
    public void ThrowUnlessSupported()
    {
        if (Array.Find(Groups, g => !Cryptography.Supports(g.Its)) is { } missing)
            throw new PlatformNotSupportedException($"The key exchange {missing.Name} is not to be had here. {Cryptography.Lacks}");
    }
}
