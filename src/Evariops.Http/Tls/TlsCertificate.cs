using System.Security.Cryptography;
using System.Text;
using Evariops.Http.Files;

namespace Evariops.Http.Tls;

/// <summary>
/// A certificate of an endpoint, and what its connections agree on with it: TLS 1.3, by the algorithms of a profile, and the versions of HTTP above it. An endpoint may have
/// several, of either profile and of any hosts.
/// </summary>
/// <remarks>
/// It is renewed without a restart: a server follows the files, and takes what they have become once they have been left alone for some seconds. Connections that are open are not
/// touched, and new ones get the new certificate. When the files are wrong, the certificate from before stays, and <see cref="HttpServerOptions.Failed"/> is told. Another host of
/// <see cref="Hosting.HttpEngine"/> calls <see cref="Renew"/> itself.
/// </remarks>
public sealed class TlsCertificate
{
    private readonly string _certificateFile, _keyFile;
    private readonly TimeProvider _clock;
    private readonly Lock _hold = new(); // of what follows. Handshakes take the identity as it is, and keep it to their end

    private readonly record struct Files(FileIdentity Certificate, FileIdentity Key);

    private volatile ServerIdentity _identity;
    private Files _read, _seen, _told; // what the identity was made of, what there was at the last look, and what was told to be wrong

    /// <summary>Who the server is now, by this certificate.</summary>
    internal ServerIdentity Identity => _identity;

    internal bool OffersHttp2 { get; }

    /// <summary>Reads the certificate and its key.</summary>
    /// <param name="certificate">The file of the certificate and of those that vouch for it, in PEM.</param>
    /// <param name="key">The file of its private key, in PEM.</param>
    /// <param name="profile">What clients are to have: <see cref="TlsProfile.Strict"/> unless it is told otherwise. The key of the certificate is of that profile.</param>
    /// <param name="offersHttp2">Whether clients may choose HTTP/2 as well as HTTP/1.1: they may, unless it is told otherwise.</param>
    /// <exception cref="CryptographicException">They are no certificate and no key, or do not go together.</exception>
    /// <exception cref="NotSupportedException">The key is not of the profile.</exception>
    /// <exception cref="PlatformNotSupportedException">The system's cryptography does not know such a key.</exception>
    public TlsCertificate(string certificate, string key, TlsProfile? profile = null, bool offersHttp2 = true)
        : this(certificate, key, profile, offersHttp2, TimeProvider.System)
    {
    }

    /// <summary>One whose sessions are timed by a clock that a test moves.</summary>
    internal TlsCertificate(string certificate, string key, TlsProfile? profile, bool offersHttp2, TimeProvider clock)
    {
        (_certificateFile, _keyFile) = (Path.GetFullPath(certificate), Path.GetFullPath(key));
        (OffersHttp2, _clock) = (offersHttp2, clock);
        _read = _seen = Look();
        _identity = Read(profile ?? TlsProfile.Strict);
    }

    /// <summary>What clients are to have.</summary>
    public TlsProfile Profile => _identity.Profile;

    /// <summary>Until when the certificate that new connections get is good. It is another once the certificate is renewed.</summary>
    public DateTimeOffset NotAfter => _identity.NotAfter;

    // ---- Renewing -----------------------------------------------------------------------------------------------

    /// <summary>
    /// Reads the files again, at once. New connections get what they hold; those that are open, and the handshakes under way, go on with what they have. No client goes on with a session
    /// that another certificate began.
    /// </summary>
    /// <exception cref="IOException">The files cannot be read. The certificate from before stays, as with the others.</exception>
    /// <exception cref="UnauthorizedAccessException">The same.</exception>
    /// <exception cref="CryptographicException">They are no certificate and no key, or do not go together.</exception>
    /// <exception cref="NotSupportedException">The key is not of the profile, which does not change.</exception>
    public void Renew()
    {
        lock (_hold)
        {
            Files now = Look(); // first: what changes while it is read is read again
            ServerIdentity next = Read(Profile);
            _read = now;
            if (next.Message.AsSpan().SequenceEqual(_identity.Message))
                next.Dispose(); // the files are others, and the certificate is not: its sessions go on
            else
                _identity = next; // that from before is left to the collector, for handshakes have it
        }
    }

    /// <summary>
    /// Now and then: renews the certificate when its files have changed, and have not since the last look, for whoever writes the one may not have written the other yet. While they are wrong they are read
    /// again each time, and that is told once.
    /// </summary>
    /// <exception cref="CryptographicException">They are wrong.</exception>
    internal void Follow()
    {
        lock (_hold)
        {
            Files now = Look();
            bool isStill = now == _seen;
            _seen = now;
            if (now == _read || !isStill)
                return;
            try
            {
                Renew();
            }
            catch (Exception e)
            {
                if (now == _told)
                    return;
                _told = now;
                throw new CryptographicException($"The certificate cannot be renewed, and the one from before stays, which is good until {NotAfter:u}: '{_certificateFile}' has changed, or its key.", e);
            }
        }
    }

    private ServerIdentity Read(TlsProfile profile) => new(File.ReadAllText(_certificateFile), File.ReadAllText(_keyFile), profile, _clock);

    private Files Look()
    {
        FileIdentity.TryRead(Encoding.UTF8.GetBytes(_certificateFile), out FileIdentity certificate); // that of none is one, too
        FileIdentity.TryRead(Encoding.UTF8.GetBytes(_keyFile), out FileIdentity key);
        return new(certificate, key);
    }
}
