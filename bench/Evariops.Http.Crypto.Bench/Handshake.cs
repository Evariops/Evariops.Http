using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Evariops.Http.Crypto.Bench;

/// <summary>
/// The cryptography of a connection over TCP, from the hello of a client to the sessions that it is given, and nothing else of it: the calls of <c>ServerHandshake</c>,
/// <c>KeySchedule</c>, <c>RecordKeys</c> and <c>Sessions</c>, in their order and of their lengths. Who changes those changes this.
/// </summary>
internal sealed class Handshake : IDisposable
{
    private const int ClientExtensions = 250, HelloBesideShare = 90, Finished = 4 + IHash.Length, SessionText = 64, SessionName = 16;

    private static readonly byte[] s_strictShare = MLKem.GenerateKey(MLKemAlgorithm.MLKem1024).ExportEncapsulationKey(),
        s_webShare = MLKem.GenerateKey(MLKemAlgorithm.MLKem768).ExportEncapsulationKey(), s_point = NewPoint();

    private readonly IHandshakeCrypto _crypto;
    private readonly bool _isStrict, _isResumed;
    private readonly ISigner _signer;
    private readonly ICipher _sessions;
    private readonly byte[] _hello, _serverHello, _extensions = new byte[20], _certificate, _salt = new byte[IHash.Length], _ofNothing = SHA384.HashData([]);
    private readonly byte[] _signature = new byte[8 + 4627], _record = new byte[1 << 14], _ciphertext = new byte[1568], _session = new byte[SessionText + ICipher.Tag];

    public Handshake(IHandshakeCrypto crypto, bool isStrict, bool isResumed)
    {
        (_crypto, _isStrict, _isResumed) = (crypto, isStrict, isResumed);
        Identity identity = isStrict ? Identity.Strict : Identity.Web;
        int share = isStrict ? s_strictShare.Length : s_webShare.Length + s_point.Length;
        _hello = new byte[share + ClientExtensions];
        _serverHello = new byte[HelloBesideShare + (isStrict ? 1568 : 1088 + 32)];
        _certificate = new byte[13 + identity.Certificate.RawDataMemory.Length];
        _signer = crypto.NewSigner(identity);
        _sessions = crypto.NewCipher(new byte[ICipher.KeyLength]);
        _sessions.Seal(new byte[ICipher.Nonce], new byte[SessionText], _session.AsSpan(0, SessionText), _session.AsSpan(SessionText), new byte[SessionName]);
    }

    private static byte[] NewPoint()
    {
        using X25519DiffieHellman key = X25519DiffieHellman.GenerateKey();
        return key.ExportPublicKey();
    }

    public void Run()
    {
        const int Length = IHash.Length;
        Span<byte> shared = stackalloc byte[64], secret = stackalloc byte[Length], salt = stackalloc byte[Length], client = stackalloc byte[Length], server = stackalloc byte[Length];
        Span<byte> proof = stackalloc byte[Length], none = stackalloc byte[Length];
        none.Clear();
        _salt.CopyTo(salt);
        using IHash said = _crypto.NewHash();

        said.Add(_hello);
        if (_isResumed)
        {
            Span<byte> session = _record.AsSpan(0, _session.Length);
            if (!_sessions.TryOpen(new byte[ICipher.Nonce], _session.AsSpan(0, SessionText), session[..SessionText], _session.AsSpan(SessionText), new byte[SessionName]))
                throw new CryptographicException("A session is not what was sealed.");
            _crypto.Extract(session[..Length], none, secret);
            Label(secret, "res binder"u8, _ofNothing, client);
            Finish(said, client, proof);
            Label(secret, "derived"u8, _ofNothing, salt);
        }

        if (_isStrict)
        {
            shared = shared[..32];
            _crypto.Encapsulate(MLKemAlgorithm.MLKem1024, s_strictShare, _ciphertext, shared);
        }
        else
        {
            _crypto.Encapsulate(MLKemAlgorithm.MLKem768, s_webShare, _ciphertext.AsSpan(0, 1088), shared[..32]);
            _crypto.AgreeX25519(s_point, _ciphertext.AsSpan(1088, 32), shared[32..]);
        }

        said.Add(_serverHello);
        _crypto.Extract(shared, salt, secret);
        Derive(said, secret, "c hs traffic"u8, client);
        Derive(said, secret, "s hs traffic"u8, server);
        using (ICipher theirs = NewKeys(client), ours = NewKeys(server))
        {
            int flight = _extensions.Length;
            said.Add(_extensions);
            if (!_isResumed)
            {
                Span<byte> content = stackalloc byte[64 + 34 + Length];
                said.Add(_certificate);
                said.Current(content[^Length..]);
                int length = 8 + _signer.Sign(content, _signature.AsSpan(8));
                said.Add(_signature.AsSpan(0, length));
                flight += _certificate.Length + length;
            }

            Finish(said, server, proof);
            said.Add(_record.AsSpan(0, Finished));
            flight += Finished;
            Finish(said, client, proof);
            Seal(ours, flight + 1);

            Label(secret, "derived"u8, _ofNothing, salt);
            _crypto.Extract(none, salt, secret);
            Derive(said, secret, "c ap traffic"u8, client);
            Derive(said, secret, "s ap traffic"u8, server);
            Seal(theirs, Finished + 1); // in the place of opening what the client finishes with, which costs the same
        }

        using (ICipher theirs = NewKeys(client), ours = NewKeys(server))
        {
            said.Add(_record.AsSpan(0, Finished));
            Derive(said, secret, "res master"u8, salt);
            int sessions = _isResumed ? 1 : 2;
            for (int i = 0; i < sessions; i++)
            {
                Label(salt, "resumption"u8, [(byte)i], client);
                Seal(_sessions, SessionText);
            }

            Seal(ours, (sessions * 124) + 1);
        }
    }

    private void Seal(ICipher cipher, int length) => cipher.Seal(new byte[ICipher.Nonce], _record.AsSpan(0, length), _record.AsSpan(0, length), _record.AsSpan(length, ICipher.Tag), _hello.AsSpan(0, 5));

    /// <summary>The keys of one way of a connection.</summary>
    private ICipher NewKeys(ReadOnlySpan<byte> secret)
    {
        Span<byte> key = stackalloc byte[ICipher.KeyLength], nonce = stackalloc byte[ICipher.Nonce];
        Label(secret, "key"u8, default, key);
        Label(secret, "iv"u8, default, nonce);
        return _crypto.NewCipher(key);
    }

    private void Derive(IHash said, ReadOnlySpan<byte> secret, ReadOnlySpan<byte> label, Span<byte> into)
    {
        Span<byte> now = stackalloc byte[IHash.Length];
        said.Current(now);
        Label(secret, label, now, into);
    }

    private void Finish(IHash said, ReadOnlySpan<byte> secret, Span<byte> into)
    {
        Span<byte> key = stackalloc byte[IHash.Length], now = stackalloc byte[IHash.Length];
        Label(secret, "finished"u8, default, key);
        said.Current(now);
        _crypto.Hmac(key, now, into);
    }

    private void Label(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> label, ReadOnlySpan<byte> context, Span<byte> into) => Label(_crypto, secret, label, context, into);

    /// <summary>HKDF-Expand-Label (RFC 9846, 7.1).</summary>
    public static void Label(ICrypto crypto, ReadOnlySpan<byte> secret, ReadOnlySpan<byte> label, ReadOnlySpan<byte> context, Span<byte> into)
    {
        ReadOnlySpan<byte> prefix = "tls13 "u8;
        Span<byte> info = stackalloc byte[4 + prefix.Length + label.Length + context.Length];
        BinaryPrimitives.WriteUInt16BigEndian(info, (ushort)into.Length);
        info[2] = (byte)(prefix.Length + label.Length);
        prefix.CopyTo(info[3..]);
        label.CopyTo(info[(3 + prefix.Length)..]);
        info[3 + prefix.Length + label.Length] = (byte)context.Length;
        context.CopyTo(info[(4 + prefix.Length + label.Length)..]);
        crypto.Expand(secret, info, into);
    }

    public void Dispose()
    {
        _signer.Dispose();
        _sessions.Dispose();
    }
}
