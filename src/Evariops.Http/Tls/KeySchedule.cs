using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Evariops.Http.Tls;

/// <summary>
/// The secrets of a connection (RFC 9846, 7.1): each comes from the one before it, from what the two ends agreed on, and from all that they told each
/// other up to there, which this counts as it goes.
/// </summary>
internal sealed class KeySchedule : IDisposable
{
    public const int MostHash = 48;

    /// <summary>What every handshake of a hash begins with that has no secret of a session: no client can change it.</summary>
    private sealed class Beginning
    {
        public readonly byte[] OfNothing, Salt;

        public Beginning(HashAlgorithmName hash, int length)
        {
            OfNothing = CryptographicOperations.HashData(hash, ReadOnlySpan<byte>.Empty);
            Span<byte> none = stackalloc byte[length], early = stackalloc byte[length];
            none.Clear();
            TlsCryptography.OfSystem.Extract(hash, none, none, early); // it is the same by any
            Salt = new byte[length];
            ExpandLabel(TlsCryptography.OfSystem, hash, early, "derived"u8, OfNothing, Salt);
        }
    }

    private static readonly Beginning s_sha256 = new(HashAlgorithmName.SHA256, 32), s_sha384 = new(HashAlgorithmName.SHA384, 48);

    private readonly TlsCryptography _cryptography;
    private readonly HashAlgorithmName _hash;
    private readonly Beginning _beginning;
    private readonly TlsHash _said;
    private readonly byte[] _secret;
    private byte[] _salt; // what there was before the two ends share anything

    public KeySchedule(TlsCryptography cryptography, HashAlgorithmName hash)
    {
        (_cryptography, _hash) = (cryptography, hash);
        _beginning = hash == HashAlgorithmName.SHA384 ? s_sha384 : s_sha256;
        _said = cryptography.NewHash(hash);
        _salt = _beginning.Salt;
        _secret = new byte[_salt.Length];
    }

    /// <summary>The bytes of a hash, and of each secret.</summary>
    public int Length => _secret.Length;

    /// <summary>A whole message, of either end.</summary>
    public void Add(ReadOnlySpan<byte> message) => _said.Add(message);

    /// <summary>The client is asked for another hello: its first counts by its hash alone (RFC 9846, 4.1).</summary>
    public void ShortenHello()
    {
        const int MessageHash = 254;
        Span<byte> message = stackalloc byte[4 + MostHash];
        message[0] = MessageHash;
        message[1] = message[2] = 0;
        message[3] = (byte)Length;
        _said.Current(message[4..]);
        _said.Restart();
        _said.Add(message[..(4 + Length)]);
    }

    /// <summary>The hash of all that was said.</summary>
    public void Said(Span<byte> into) => _said.Current(into);

    /// <summary>
    /// The client goes on with a session. What was said up to here ends with its hello, without the proofs that are at the end of that (RFC 9846, 4.3.11.2). False when the
    /// proof is of another secret, or of another hello.
    /// </summary>
    public bool Resume(ReadOnlySpan<byte> session, ReadOnlySpan<byte> proof)
    {
        Span<byte> none = stackalloc byte[Length], early = stackalloc byte[Length], key = stackalloc byte[Length], expected = stackalloc byte[Length];
        none.Clear();
        _cryptography.Extract(_hash, session, none, early);
        ExpandLabel(_cryptography, _hash, early, "res binder"u8, _beginning.OfNothing, key);
        Finish(key, expected);
        bool isRight = CryptographicOperations.FixedTimeEquals(proof, expected);
        if (isRight)
        {
            _salt = new byte[Length];
            ExpandLabel(_cryptography, _hash, early, "derived"u8, _beginning.OfNothing, _salt);
        }

        CryptographicOperations.ZeroMemory(early);
        CryptographicOperations.ZeroMemory(key);
        return isRight;
    }

    /// <summary>Once the server has said hello: the secrets of the rest of the handshake, from what the two ends share.</summary>
    public void EnterHandshake(ReadOnlySpan<byte> shared, Span<byte> client, Span<byte> server)
    {
        _cryptography.Extract(_hash, shared, _salt, _secret);
        Derive("c hs traffic"u8, client);
        Derive("s hs traffic"u8, server);
    }

    /// <summary>Once the server has finished: the secrets of what the application says.</summary>
    public void EnterApplication(Span<byte> client, Span<byte> server)
    {
        Span<byte> salt = stackalloc byte[Length], none = stackalloc byte[Length];
        none.Clear();
        ExpandLabel(_cryptography, _hash, _secret, "derived"u8, _beginning.OfNothing, salt);
        _cryptography.Extract(_hash, none, salt, _secret);
        CryptographicOperations.ZeroMemory(salt);
        Derive("c ap traffic"u8, client);
        Derive("s ap traffic"u8, server);
    }

    /// <summary>Once the client has finished: what the sessions to come have their secrets from. This makes nothing else any more.</summary>
    public void EnterSessions()
    {
        Span<byte> next = stackalloc byte[Length];
        Derive("res master"u8, next);
        next.CopyTo(_secret);
        CryptographicOperations.ZeroMemory(next);
    }

    /// <summary>The secret of a session, which is another for each nonce.</summary>
    public void MakeSession(ReadOnlySpan<byte> nonce, Span<byte> into) => ExpandLabel(_cryptography, _hash, _secret, "resumption"u8, nonce, into);

    private void Derive(ReadOnlySpan<byte> label, Span<byte> into)
    {
        Span<byte> said = stackalloc byte[Length];
        Said(said);
        ExpandLabel(_cryptography, _hash, _secret, label, said, into);
    }

    /// <summary>What an end proves by that it knows the secret of its side, and heard the same as the other (RFC 9846, 4.5.3).</summary>
    public void Finish(ReadOnlySpan<byte> secret, Span<byte> into)
    {
        Span<byte> key = stackalloc byte[Length], said = stackalloc byte[Length];
        ExpandLabel(_cryptography, _hash, secret, "finished"u8, default, key);
        Said(said);
        _cryptography.Hmac(_hash, key, said, into);
        CryptographicOperations.ZeroMemory(key);
    }

    /// <summary>HKDF-Expand-Label. The keys of the records and those of QUIC's packets come from it too.</summary>
    public static void ExpandLabel(TlsCryptography cryptography, HashAlgorithmName hash, ReadOnlySpan<byte> secret, ReadOnlySpan<byte> label, ReadOnlySpan<byte> context, Span<byte> into)
    {
        ReadOnlySpan<byte> prefix = "tls13 "u8;
        Span<byte> info = stackalloc byte[4 + prefix.Length + label.Length + context.Length];
        BinaryPrimitives.WriteUInt16BigEndian(info, (ushort)into.Length);
        info[2] = (byte)(prefix.Length + label.Length);
        prefix.CopyTo(info[3..]);
        label.CopyTo(info[(3 + prefix.Length)..]);
        info[3 + prefix.Length + label.Length] = (byte)context.Length;
        context.CopyTo(info[(4 + prefix.Length + label.Length)..]);
        cryptography.Expand(hash, secret, info, into);
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_secret);
        if (_salt != _beginning.Salt)
            CryptographicOperations.ZeroMemory(_salt);
        _said.Dispose();
    }
}
