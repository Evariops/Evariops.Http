namespace Evariops.Http.Tls;

/// <summary>
/// What the clients of an endpoint may agree on: who the server is, by a certificate for each of its profiles, and the protocols above, the best first. A client that has the
/// strict profile gets that one, whatever else it has: the other is for those that do not.
/// </summary>
internal sealed class TlsOffer
{
    /// <param name="identities">Who the server is, by one profile or by both, in any order.</param>
    /// <param name="protocols">The protocols above (RFC 7301).</param>
    public TlsOffer(ServerIdentity[] identities, byte[][] protocols)
    {
        Identities = [.. identities.OrderByDescending(static i => i.Profile == TlsProfile.Strict)];
        Protocols = protocols;
    }

    public ServerIdentity[] Identities { get; }

    public byte[][] Protocols { get; }

    /// <param name="certificates">Who the server is.</param>
    /// <param name="protocol">The one protocol above, or null: the versions of HTTP that the certificates offer.</param>
    /// <exception cref="ArgumentException">There is none, two are of one profile, or they do not offer the same versions of HTTP.</exception>
    public static TlsOffer Of(IReadOnlyList<TlsCertificate> certificates, byte[]? protocol = null)
    {
        ArgumentNullException.ThrowIfNull(certificates);
        foreach (TlsCertificate one in certificates)
            ArgumentNullException.ThrowIfNull(one, nameof(certificates));
        if (certificates.Count == 0)
            throw new ArgumentException("TLS takes a certificate.", nameof(certificates));
        if (certificates.DistinctBy(static c => c.Profile).Count() != certificates.Count)
            throw new ArgumentException("An endpoint has one certificate for each profile.", nameof(certificates));
        ServerIdentity[] identities = [.. certificates.Select(static c => c.Identity)];
        if (protocol is not null)
            return new TlsOffer(identities, [protocol]);
        if (certificates.DistinctBy(static c => c.OffersHttp2).Count() != 1)
            throw new ArgumentException("The certificates of an endpoint offer the same versions of HTTP.", nameof(certificates));
        return new TlsOffer(identities, certificates[0].OffersHttp2 ? ["h2"u8.ToArray(), "http/1.1"u8.ToArray()] : ["http/1.1"u8.ToArray()]);
    }

    /// <summary>Whether connections can agree on all of it here.</summary>
    /// <exception cref="PlatformNotSupportedException">They cannot.</exception>
    public void ThrowUnlessSupported()
    {
        if (!Array.TrueForAll(Identities, static i => i.Profile.IsSupported))
            throw new PlatformNotSupportedException("The cryptography of .NET lacks what a profile of TLS takes: ML-KEM and ML-DSA come with OpenSSL 3.5, and X25519, for browsers, with .NET 11.");
    }
}
