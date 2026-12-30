namespace Evariops.Http.Crypto.Bench;

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

/// <summary>What the server has: <c>System.Security.Cryptography</c>, by the same calls as in <c>src/</c>. On Linux, it is OpenSSL.</summary>
internal sealed class DotNetCrypto : IHandshakeCrypto
{
    public ICipher NewCipher(ReadOnlySpan<byte> key) => new Cipher(key);

    public IBlock NewBlock(ReadOnlySpan<byte> key) => new Block(key);

    public IHash NewHash() => new Hash();

    public void Hmac(ReadOnlySpan<byte> key, ReadOnlySpan<byte> bytes, Span<byte> into) => CryptographicOperations.HmacData(HashAlgorithmName.SHA384, key, bytes, into);

    public void Extract(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> salt, Span<byte> into) => HKDF.Extract(HashAlgorithmName.SHA384, secret, salt, into);

    public void Expand(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> info, Span<byte> into) => HKDF.Expand(HashAlgorithmName.SHA384, secret, into, info);

    public void Encapsulate(MLKemAlgorithm algorithm, ReadOnlySpan<byte> key, Span<byte> ciphertext, Span<byte> secret)
    {
        using MLKem theirs = MLKem.ImportEncapsulationKey(algorithm, key);
        theirs.Encapsulate(ciphertext, secret);
    }

    public void AgreeX25519(ReadOnlySpan<byte> theirs, Span<byte> ours, Span<byte> secret)
    {
        using X25519DiffieHellman key = X25519DiffieHellman.GenerateKey();
        key.ExportPublicKey(ours);
        key.DeriveRawSecretAgreement(theirs, secret);
    }

    public ISigner NewSigner(Identity identity) => identity.IsStrict ? new LatticeSigner(identity) : new PointSigner(identity);

    public void Dispose()
    {
    }

    private sealed class Cipher(ReadOnlySpan<byte> key) : ICipher
    {
        private readonly AesGcm _cipher = new(key, ICipher.Tag);

        public void Seal(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> text, Span<byte> into, Span<byte> tag, ReadOnlySpan<byte> shown) => _cipher.Encrypt(nonce, text, into, tag, shown);

        public bool TryOpen(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> text, Span<byte> into, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> shown)
        {
            try
            {
                _cipher.Decrypt(nonce, text, tag, into, shown);
                return true;
            }
            catch (AuthenticationTagMismatchException)
            {
                return false;
            }
        }

        public void Dispose() => _cipher.Dispose();
    }

    private sealed class Block : IBlock
    {
        private readonly Aes _aes = Aes.Create();
        private readonly ICryptoTransform _transform;

        public Block(ReadOnlySpan<byte> key)
        {
            _aes.Mode = CipherMode.ECB;
            _aes.Padding = PaddingMode.None;
            _transform = _aes.CreateEncryptor(key.ToArray(), null);
        }

        public void Encrypt(byte[] from, byte[] into) => _transform.TransformBlock(from, 0, IBlock.Length, into, 0);

        public void Dispose()
        {
            _transform.Dispose();
            _aes.Dispose();
        }
    }

    private sealed class Hash : IHash
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA384);

        public void Add(ReadOnlySpan<byte> bytes) => _hash.AppendData(bytes);

        public void Current(Span<byte> into) => _hash.GetCurrentHash(into);

        public void Dispose() => _hash.Dispose();
    }

    private sealed class LatticeSigner(Identity identity) : ISigner
    {
        private readonly MLDsa _key = identity.Certificate.GetMLDsaPrivateKey()!;

        public int Sign(ReadOnlySpan<byte> content, Span<byte> into)
        {
            int length = _key.Algorithm.SignatureSizeInBytes;
            _key.SignData(content, into[..length]);
            return length;
        }

        public void Dispose() => _key.Dispose();
    }

    private sealed class PointSigner(Identity identity) : ISigner
    {
        private readonly ECDsa _key = identity.Certificate.GetECDsaPrivateKey()!;

        public int Sign(ReadOnlySpan<byte> content, Span<byte> into) =>
            _key.TrySignData(content, into, HashAlgorithmName.SHA384, DSASignatureFormat.Rfc3279DerSequence, out int length) ? length : throw new CryptographicException("There is no room for a signature.");

        public void Dispose() => _key.Dispose();
    }
}
