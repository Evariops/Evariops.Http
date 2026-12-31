using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Tls;

/// <summary>The algorithms that the tests have, and what they are asked: by which keys, and by which nonces of each. It is for what no client can see, and goes wrong without a word.</summary>
/// <param name="algorithms">Whose they are, when it is not those that all tests have.</param>
/// <param name="made">Told each key and each secret that is made, which is not to be kept as it is.</param>
internal sealed class WatchedCryptography(TlsCryptography? algorithms = null, Action<ReadOnlySpan<byte>>? made = null) : TlsCryptography
{
    private readonly TlsCryptography _algorithms = algorithms ?? UnderTest.Cryptography;
    private readonly Lock _hold = new();
    private readonly List<byte[]> _keys = [];
    private readonly Dictionary<string, int> _places = [];
    private readonly HashSet<(int Key, ulong, uint)> _sealed = [];
    private readonly List<string> _twice = [];

    /// <summary>The keys of ciphers, in their order, but for those of an Initial of QUIC, which are everybody's. None when <paramref name="made"/> is told of them.</summary>
    public byte[][] Keys => [.. _keys];

    /// <summary>How many texts were sealed, each by a nonce that its key had not.</summary>
    public int Sealed => _sealed.Count;

    /// <summary>The nonces that came again.</summary>
    public string[] Twice => [.. _twice];

    private sealed class Cipher(WatchedCryptography watch, int key, TlsCipher cipher) : TlsCipher
    {
        public override bool TakesTwo => cipher.TakesTwo;

        public override void Seal(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> text, Span<byte> into, Span<byte> tag, ReadOnlySpan<byte> shown)
        {
            Watch(nonce);
            cipher.Seal(nonce, text, into, tag, shown);
        }

        public override void SealTwo(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> text, ReadOnlySpan<byte> end, Span<byte> into, ReadOnlySpan<byte> shown)
        {
            Watch(nonce);
            cipher.SealTwo(nonce, text, end, into, shown);
        }

        private void Watch(ReadOnlySpan<byte> nonce)
        {
            lock (watch._hold)
            {
                if (key >= 0 && !watch._sealed.Add((key, BitConverter.ToUInt64(nonce), BitConverter.ToUInt32(nonce[sizeof(ulong)..]))))
                    watch._twice.Add($"{key} {Convert.ToHexString(nonce)}");
            }
        }

        public override bool TryOpen(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> sealedText, ReadOnlySpan<byte> tag, Span<byte> text, ReadOnlySpan<byte> shown) => cipher.TryOpen(nonce, sealedText, tag, text, shown);

        public override void Dispose() => cipher.Dispose();
    }

    internal override TlsCipher NewCipher(ReadOnlySpan<byte> key)
    {
        made?.Invoke(key);
        if (made is not null || key.Length < TlsSuite.KeyLength)
            return new Cipher(this, -1, _algorithms.NewCipher(key));
        lock (_hold)
        {
            _keys.Add(key.ToArray());
            _places.TryAdd(Convert.ToHexString(key), _places.Count); // for the same key is the same, whoever has it
            return new Cipher(this, _places[Convert.ToHexString(key)], _algorithms.NewCipher(key));
        }
    }

    internal override TlsBlock NewBlock(ReadOnlySpan<byte> key)
    {
        made?.Invoke(key);
        return _algorithms.NewBlock(key);
    }

    internal override void Extract(HashAlgorithmName hash, ReadOnlySpan<byte> secret, ReadOnlySpan<byte> salt, Span<byte> into)
    {
        _algorithms.Extract(hash, secret, salt, into);
        made?.Invoke(into);
    }

    internal override void Expand(HashAlgorithmName hash, ReadOnlySpan<byte> secret, ReadOnlySpan<byte> info, Span<byte> into)
    {
        _algorithms.Expand(hash, secret, info, into);
        if (into.Length >= TlsSuite.KeyLength) // and not what a nonce begins with, which is no secret
            made?.Invoke(into);
    }

    internal override bool TryEncapsulate(MLKemAlgorithm algorithm, ReadOnlySpan<byte> theirs, Span<byte> ciphertext, Span<byte> secret)
    {
        bool isKey = _algorithms.TryEncapsulate(algorithm, theirs, ciphertext, secret);
        made?.Invoke(secret);
        return isKey;
    }

    internal override bool TryAgreeX25519(ReadOnlySpan<byte> theirs, Span<byte> ours, Span<byte> secret)
    {
        bool isKey = _algorithms.TryAgreeX25519(theirs, ours, secret);
        made?.Invoke(secret);
        return isKey;
    }

    public override bool Supports(TlsKeyExchanges keyExchanges) => _algorithms.Supports(keyExchanges);

    internal override string Lacks => _algorithms.Lacks;

    internal override TlsHash NewHash(HashAlgorithmName hash) => _algorithms.NewHash(hash);

    internal override void Hmac(HashAlgorithmName hash, ReadOnlySpan<byte> key, ReadOnlySpan<byte> bytes, Span<byte> into) => _algorithms.Hmac(hash, key, bytes, into);

    internal override TlsSigner NewSigner(X509Certificate2 certificate, TlsSignature signature) => _algorithms.NewSigner(certificate, signature);
}
