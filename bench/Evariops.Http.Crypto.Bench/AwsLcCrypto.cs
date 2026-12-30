namespace Evariops.Http.Crypto.Bench;

using System.Security.Cryptography;
using Evariops.Http.AwsLc;
using Aws = Evariops.Http.AwsLc.AwsLc;

/// <summary>AWS-LC, by <c>bench/Evariops.Http.AwsLc</c>.</summary>
internal sealed class AwsLcCrypto : IHandshakeCrypto
{
    public ICipher NewCipher(ReadOnlySpan<byte> key) => new Cipher(key);

    public IBlock NewBlock(ReadOnlySpan<byte> key) => new Block(key);

    public IHash NewHash() => new Hash();

    public void Hmac(ReadOnlySpan<byte> key, ReadOnlySpan<byte> bytes, Span<byte> into) => Aws.Hmac(key, bytes, into);

    public void Extract(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> salt, Span<byte> into) => Aws.Extract(secret, salt, into);

    public void Expand(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> info, Span<byte> into) => Aws.Expand(secret, info, into);

    public void Encapsulate(MLKemAlgorithm algorithm, ReadOnlySpan<byte> key, Span<byte> ciphertext, Span<byte> secret) =>
        Aws.Encapsulate(algorithm == MLKemAlgorithm.MLKem768 ? KemAlgorithm.MlKem768 : KemAlgorithm.MlKem1024, key, ciphertext, secret);

    public void AgreeX25519(ReadOnlySpan<byte> theirs, Span<byte> ours, Span<byte> secret)
    {
        Span<byte> key = stackalloc byte[32];
        Aws.MakeX25519(ours, key);
        Aws.AgreeX25519(key, theirs, secret);
        CryptographicOperations.ZeroMemory(key);
    }

    public ISigner NewSigner(Identity identity) => new Signer(identity);

    public void Dispose()
    {
    }

    private sealed class Cipher(ReadOnlySpan<byte> key) : ICipher
    {
        private readonly AwsLcAesGcm _cipher = new(key);

        public void Seal(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> text, Span<byte> into, Span<byte> tag, ReadOnlySpan<byte> shown) => _cipher.Seal(nonce, text, into, tag, shown);

        public bool TryOpen(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> text, Span<byte> into, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> shown) => _cipher.TryOpen(nonce, text, into, tag, shown);

        public void Dispose() => _cipher.Dispose();
    }

    private sealed class Block(ReadOnlySpan<byte> key) : IBlock
    {
        private readonly AwsLcBlock _block = new(key);

        public void Encrypt(byte[] from, byte[] into) => _block.Encrypt(from, into);

        public void Dispose() => _block.Dispose();
    }

    private sealed class Hash : IHash
    {
        private readonly AwsLcHash _hash = new();

        public void Add(ReadOnlySpan<byte> bytes) => _hash.Add(bytes);

        public void Current(Span<byte> into) => _hash.Current(into);

        public void Dispose() => _hash.Dispose();
    }

    /// <summary>All threads sign by one key, as those of the server do by that of its certificate.</summary>
    private sealed class Signer(Identity identity) : ISigner
    {
        private static readonly AwsLcSigner s_strict = new(Identity.Strict.Pkcs8, hashes: false), s_web = new(Identity.Web.Pkcs8, hashes: true);

        private readonly AwsLcSigner _key = identity.IsStrict ? s_strict : s_web;

        public int Sign(ReadOnlySpan<byte> content, Span<byte> into) => _key.Sign(content, into);

        public void Dispose()
        {
        }
    }
}
