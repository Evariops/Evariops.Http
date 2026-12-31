using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Evariops.Http.Tls;

/// <summary>
/// By whose algorithms the TLS of a server is made, that of HTTP/3 too. Clients see no difference: all that goes over the wire is
/// the same. A server that is told nothing has those of the system, by .NET; a library beside this one brings others, as <c>Evariops.Http.AwsLc</c> does.
/// </summary>
/// <remarks>Certificates and their keys are read by .NET, whoever signs with them, and numbers that nobody can tell are its own too.</remarks>
public abstract class TlsCryptography
{
    /// <summary>Only libraries that this one knows have others.</summary>
    internal TlsCryptography()
    {
    }

    /// <summary>That of the system, its OpenSSL or that of Windows, by <c>System.Security.Cryptography</c>: what a server has unless it is told otherwise.</summary>
    internal static TlsCryptography OfSystem { get; } = new DotNetCryptography();

    /// <summary>Whether all of these key exchanges are to be had here, by this.</summary>
    /// <param name="keyExchanges">One of them, or several.</param>
    public abstract bool Supports(TlsKeyExchanges keyExchanges);

    /// <summary>What is said when a key exchange is not to be had: what it takes.</summary>
    internal abstract string Lacks { get; }

    /// <summary>AES-GCM under one key, of 16 or of 32 bytes.</summary>
    internal abstract TlsCipher NewCipher(ReadOnlySpan<byte> key);

    /// <summary>AES of one block under a key, of 16 or of 32 bytes.</summary>
    internal abstract TlsBlock NewBlock(ReadOnlySpan<byte> key);

    /// <summary>A hash of what comes piece by piece. SHA-256 and SHA-384 are what TLS and QUIC take, here as below.</summary>
    internal abstract TlsHash NewHash(HashAlgorithmName hash);

    internal abstract void Hmac(HashAlgorithmName hash, ReadOnlySpan<byte> key, ReadOnlySpan<byte> bytes, Span<byte> into);

    /// <summary>HKDF-Extract (RFC 5869, 2.2).</summary>
    internal abstract void Extract(HashAlgorithmName hash, ReadOnlySpan<byte> secret, ReadOnlySpan<byte> salt, Span<byte> into);

    /// <summary>HKDF-Expand (RFC 5869, 2.3).</summary>
    internal abstract void Expand(HashAlgorithmName hash, ReadOnlySpan<byte> secret, ReadOnlySpan<byte> info, Span<byte> into);

    /// <summary>Makes a secret for who has the other half of a key, and what tells it to them. False when the key is none (FIPS 203, 7.2).</summary>
    internal abstract bool TryEncapsulate(MLKemAlgorithm algorithm, ReadOnlySpan<byte> theirs, Span<byte> ciphertext, Span<byte> secret);

    /// <summary>Makes a key of X25519 for this once, and the secret that it has with another. False when that one makes the same secret with any (RFC 9846, 7.4.2).</summary>
    internal abstract bool TryAgreeX25519(ReadOnlySpan<byte> theirs, Span<byte> ours, Span<byte> secret);

    /// <summary>What signs by the private key of a certificate, as its kind has it.</summary>
    internal abstract TlsSigner NewSigner(X509Certificate2 certificate, TlsSignature signature);
}

/// <summary>AES-GCM under one key, for one thread at a time. What goes in lies where what comes out goes, or elsewhere, and not half in it.</summary>
internal abstract class TlsCipher : IDisposable
{
    public const int Nonce = 12, Tag = 16;

    /// <param name="nonce">Never the same twice.</param>
    /// <param name="text">What nobody else is to read.</param>
    /// <param name="into">What they see of it: as many bytes.</param>
    /// <param name="tag">What shows that nothing was changed.</param>
    /// <param name="shown">What all may read, and nobody change.</param>
    public abstract void Seal(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> text, Span<byte> into, Span<byte> tag, ReadOnlySpan<byte> shown);

    /// <summary>Whether a text is read from where it is though the end of it is elsewhere. If not, both are copied to where they go first.</summary>
    public virtual bool TakesTwo => false;

    /// <summary>The same for a text in two pieces. What is made of the first, of the second and the tag lie one behind the other.</summary>
    /// <param name="nonce">Never the same twice.</param>
    /// <param name="text">What nobody else is to read.</param>
    /// <param name="end">The rest of it, a few bytes.</param>
    /// <param name="into">What they see of it: as many bytes as the two have, and <see cref="Tag"/>.</param>
    /// <param name="shown">What all may read, and nobody change.</param>
    public virtual void SealTwo(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> text, ReadOnlySpan<byte> end, Span<byte> into, ReadOnlySpan<byte> shown)
    {
        text.CopyTo(into);
        end.CopyTo(into[text.Length..]);
        Seal(nonce, into[..^Tag], into[..^Tag], into[^Tag..], shown);
    }

    /// <summary>False when it was not sealed so, or was changed since: there is no text then.</summary>
    public abstract bool TryOpen(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> sealedText, ReadOnlySpan<byte> tag, Span<byte> text, ReadOnlySpan<byte> shown);

    public abstract void Dispose();
}

/// <summary>AES of one block, each by itself, for one thread at a time.</summary>
internal abstract class TlsBlock : IDisposable
{
    public const int Length = 16;

    public abstract void Encrypt(ReadOnlySpan<byte> from, byte[] into);

    public abstract void Dispose();
}

/// <summary>The hash of all that has come, for one thread at a time.</summary>
internal abstract class TlsHash : IDisposable
{
    public abstract void Add(ReadOnlySpan<byte> bytes);

    /// <summary>That of what has come up to here. More may come.</summary>
    public abstract void Current(Span<byte> into);

    /// <summary>Forgets what has come.</summary>
    public abstract void Restart();

    public abstract void Dispose();
}

/// <summary>What signs, for any number of threads at once.</summary>
internal abstract class TlsSigner : IDisposable
{
    /// <summary>Signs, and gives the bytes of the signature.</summary>
    public abstract int Sign(ReadOnlySpan<byte> content, Span<byte> into);

    public abstract void Dispose();
}
