using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Evariops.Http.Tls13;

/// <summary>
/// The secrets of a connection (RFC 9846, 7.1): each comes from the one before it, from what the two ends agreed on, and from all that they told each
/// other up to there, which this counts as it goes.
/// </summary>
internal sealed class KeySchedule : IDisposable
{
    public const int MostHash = 48;

    /// <summary>What every handshake of a hash begins with, as none has a key from before: no client can change it.</summary>
    private sealed class Beginning
    {
        public readonly byte[] OfNothing, Salt;

        public Beginning(HashAlgorithmName hash, int length)
        {
            OfNothing = CryptographicOperations.HashData(hash, ReadOnlySpan<byte>.Empty);
            Span<byte> none = stackalloc byte[length], early = stackalloc byte[length];
            none.Clear();
            HKDF.Extract(hash, none, none, early);
            Salt = new byte[length];
            ExpandLabel(hash, early, "derived"u8, OfNothing, Salt);
        }
    }

    private static readonly Beginning s_sha256 = new(HashAlgorithmName.SHA256, 32), s_sha384 = new(HashAlgorithmName.SHA384, 48);

    private readonly HashAlgorithmName _hash;
    private readonly Beginning _beginning;
    private readonly IncrementalHash _said;
    private readonly byte[] _secret;

    public KeySchedule(HashAlgorithmName hash)
    {
        _hash = hash;
        _beginning = hash == HashAlgorithmName.SHA384 ? s_sha384 : s_sha256;
        _said = IncrementalHash.CreateHash(hash);
        _secret = new byte[_beginning.Salt.Length];
    }

    /// <summary>The bytes of a hash, and of each secret.</summary>
    public int Length => _secret.Length;

    /// <summary>A whole message, of either end.</summary>
    public void Add(ReadOnlySpan<byte> message) => _said.AppendData(message);

    /// <summary>The client is asked for another hello: its first counts by its hash alone (RFC 9846, 4.1).</summary>
    public void ShortenHello()
    {
        const int MessageHash = 254;
        Span<byte> message = stackalloc byte[4 + MostHash];
        message[0] = MessageHash;
        message[1] = message[2] = 0;
        message[3] = (byte)Length;
        _said.GetHashAndReset(message[4..]);
        _said.AppendData(message[..(4 + Length)]);
    }

    /// <summary>The hash of all that was said.</summary>
    public void Said(Span<byte> into) => _said.GetCurrentHash(into);

    /// <summary>Once the server has said hello: the secrets of the rest of the handshake, from what the two ends share.</summary>
    public void EnterHandshake(ReadOnlySpan<byte> shared, Span<byte> client, Span<byte> server)
    {
        HKDF.Extract(_hash, shared, _beginning.Salt, _secret);
        Derive("c hs traffic"u8, client);
        Derive("s hs traffic"u8, server);
    }

    /// <summary>Once the server has finished: the secrets of what the application says.</summary>
    public void EnterApplication(Span<byte> client, Span<byte> server)
    {
        Span<byte> salt = stackalloc byte[Length], none = stackalloc byte[Length];
        none.Clear();
        ExpandLabel(_hash, _secret, "derived"u8, _beginning.OfNothing, salt);
        HKDF.Extract(_hash, none, salt, _secret);
        CryptographicOperations.ZeroMemory(salt);
        Derive("c ap traffic"u8, client);
        Derive("s ap traffic"u8, server);
    }

    private void Derive(ReadOnlySpan<byte> label, Span<byte> into)
    {
        Span<byte> said = stackalloc byte[Length];
        Said(said);
        ExpandLabel(_hash, _secret, label, said, into);
    }

    /// <summary>What an end proves by that it knows the secret of its side, and heard the same as the other (RFC 9846, 4.5.3).</summary>
    public void Finish(ReadOnlySpan<byte> secret, Span<byte> into)
    {
        Span<byte> key = stackalloc byte[Length], said = stackalloc byte[Length];
        ExpandLabel(_hash, secret, "finished"u8, default, key);
        Said(said);
        CryptographicOperations.HmacData(_hash, key, said, into);
        CryptographicOperations.ZeroMemory(key);
    }

    /// <summary>HKDF-Expand-Label. The keys of the records and those of QUIC's packets come from it too.</summary>
    public static void ExpandLabel(HashAlgorithmName hash, ReadOnlySpan<byte> secret, ReadOnlySpan<byte> label, ReadOnlySpan<byte> context, Span<byte> into)
    {
        ReadOnlySpan<byte> prefix = "tls13 "u8;
        Span<byte> info = stackalloc byte[4 + prefix.Length + label.Length + context.Length];
        BinaryPrimitives.WriteUInt16BigEndian(info, (ushort)into.Length);
        info[2] = (byte)(prefix.Length + label.Length);
        prefix.CopyTo(info[3..]);
        label.CopyTo(info[(3 + prefix.Length)..]);
        info[3 + prefix.Length + label.Length] = (byte)context.Length;
        context.CopyTo(info[(4 + prefix.Length + label.Length)..]);
        HKDF.Expand(hash, secret, into, info);
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_secret);
        _said.Dispose();
    }
}
