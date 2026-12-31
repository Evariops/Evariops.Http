using System.Security.Cryptography;
using System.Text;
using Evariops.Http.Files;

namespace Evariops.Http.Tls;

/// <summary>
/// A certificate of an endpoint, and the versions of HTTP that are spoken under it. How the server signs is by its key, which is of ML-DSA-87, of ECDSA on the curve P-384, or of RSA with 2048 bits or more. An endpoint may
/// have several, of any of these and of any hosts; the key exchange is the endpoint's to say (<see cref="TlsKeyExchanges"/>).
/// </summary>
/// <remarks>
/// It is renewed without a restart: a server follows the files, and takes what they have become once they have been left alone for some seconds. Connections that are open are not
/// touched, and new ones get the new certificate. When the files are wrong, the certificate from before stays, and <see cref="HttpServerOptions.Logger"/> is told. Another host of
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
    /// <param name="offersHttp2">Whether clients may choose HTTP/2 as well as HTTP/1.1: they may, unless it is told otherwise.</param>
    /// <exception cref="CryptographicException">They are no certificate and no key, or do not go together.</exception>
    /// <exception cref="NotSupportedException">The key is none of those that a server signs with here.</exception>
    /// <exception cref="PlatformNotSupportedException">The system's cryptography does not know such a key.</exception>
    public TlsCertificate(string certificate, string key, bool offersHttp2 = true)
        : this(certificate, key, offersHttp2, TimeProvider.System)
    {
    }

    /// <summary>One whose sessions are timed by a clock that a test moves.</summary>
    internal TlsCertificate(string certificate, string key, bool offersHttp2, TimeProvider clock)
    {
        (_certificateFile, _keyFile) = (Path.GetFullPath(certificate), Path.GetFullPath(key));
        (OffersHttp2, _clock) = (offersHttp2, clock);
        _read = _seen = Look();
        _identity = Read(before: null);
    }

    /// <summary>
    /// A certificate for <c>localhost</c>, <c>127.0.0.1</c> and <c>::1</c>, to try an application with TLS on the machine where it is written. It signs itself, and is made the first time: it stays the same afterwards, for a
    /// year, so that a browser or curl that is told to trust it is told once. It is of ECDSA on the curve P-384, as those that browsers take.
    /// </summary>
    /// <remarks>No other machine takes it for anything, and its key is a file that this account alone may read: it is not for an application that others use.</remarks>
    /// <param name="directory">
    /// Where to keep it, as <c>localhost.crt</c> and <c>localhost.key</c>. By default, a directory of this account: <c>~/.local/share/Evariops.Http</c> on Linux, <c>%LocalAppData%\Evariops.Http</c> on Windows.
    /// </param>
    /// <exception cref="IOException">It cannot be kept there.</exception>
    /// <exception cref="UnauthorizedAccessException">The same.</exception>
    public static TlsCertificate ForDevelopment(string? directory = null) => DevelopmentCertificate.In(Path.GetFullPath(directory ?? DevelopmentCertificate.DefaultDirectory), TimeProvider.System);

    /// <summary>How the server signs with it, which stays the same however often it is renewed.</summary>
    internal TlsSignature Signature => _identity.Signature;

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
    /// <exception cref="NotSupportedException">The key is of another kind than that before.</exception>
    public void Renew()
    {
        lock (_hold)
        {
            Files now = Look(); // first: what changes while it is read is read again
            ServerIdentity next = Read(Signature);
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
    /// <returns>Whether it was renewed.</returns>
    /// <exception cref="CryptographicException">They are wrong.</exception>
    internal bool Follow()
    {
        lock (_hold)
        {
            Files now = Look();
            bool isStill = now == _seen;
            _seen = now;
            if (now == _read || !isStill)
                return false;
            ServerIdentity before = _identity;
            try
            {
                Renew();
            }
            catch (Exception)
            {
                if (now == _told)
                    return false;
                _told = now;
                throw;
            }

            _warnedAt = null;
            return _identity != before;
        }
    }

    private DateTimeOffset? _warnedAt;

    /// <summary>
    /// Whether somebody is to be told, once a day, that nobody renews it: when a fifth of its time is left, or a month if that is less. Those that renew do it before, with a third of it left for most.
    /// </summary>
    internal bool IsToBeRenewed()
    {
        DateTimeOffset now = _clock.GetUtcNow();
        ServerIdentity identity = _identity;
        TimeSpan fifth = (identity.NotAfter - identity.NotBefore) / 5, month = TimeSpan.FromDays(30);
        if (identity.NotAfter - now > (fifth < month ? fifth : month) || now - _warnedAt < TimeSpan.FromDays(1))
            return false;
        _warnedAt = now;
        return true;
    }

    /// <summary>Whether it is good no more.</summary>
    internal bool IsOver => _clock.GetUtcNow() > NotAfter;

    /// <summary>Its file, as whoever runs the server knows it.</summary>
    internal string File => _certificateFile;

    private ServerIdentity Read(TlsSignature? before) => new(System.IO.File.ReadAllText(_certificateFile), System.IO.File.ReadAllText(_keyFile), before, _clock);

    private Files Look()
    {
        FileIdentity.TryRead(NameOf(_certificateFile), out FileIdentity certificate); // that of none is one, too
        FileIdentity.TryRead(NameOf(_keyFile), out FileIdentity key);
        return new(certificate, key);
    }

    /// <summary>Linux takes a path as it was given: a step up behind a link leads to where the link does, and only the system knows where that is.</summary>
    private static byte[] NameOf(string file) => OperatingSystem.IsWindows() ? FileNames.KeyOf(file) : Encoding.UTF8.GetBytes(file);
}
