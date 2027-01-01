using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Evariops.Http.Tls;

/// <summary>The algorithms of <c>System.Security.Cryptography</c>.</summary>
internal sealed class DotNetCryptography : TlsCryptography
{
    public override bool Supports(TlsKeyExchanges keyExchanges) => ((keyExchanges & (TlsKeyExchanges.MLKem1024 | TlsKeyExchanges.X25519MLKem768)) == 0 || MLKem.IsSupported)
        && ((keyExchanges & (TlsKeyExchanges.X25519MLKem768 | TlsKeyExchanges.X25519)) == 0 || HasX25519);

    internal override string Lacks => "ML-KEM comes with OpenSSL 3.5, or with an up-to-date Windows 11 or Server 2025, and X25519 with .NET 11.";

    internal override TlsCipher NewCipher(ReadOnlySpan<byte> key) => new Cipher(key);

    internal override TlsBlock NewBlock(ReadOnlySpan<byte> key) => new Block(key);

    internal override TlsHash NewHash(HashAlgorithmName hash) => new Hash(hash);

    // ---- What makes secrets, and cleans behind it ---------------------------------------------------------------

    internal override void Hmac(HashAlgorithmName hash, ReadOnlySpan<byte> key, ReadOnlySpan<byte> bytes, Span<byte> into)
    {
        CryptographicOperations.HmacData(hash, key, bytes, into);
        Registers.Clean();
    }

    internal override void Extract(HashAlgorithmName hash, ReadOnlySpan<byte> secret, ReadOnlySpan<byte> salt, Span<byte> into)
    {
        HKDF.Extract(hash, secret, salt, into);
        Registers.Clean();
    }

    internal override void Expand(HashAlgorithmName hash, ReadOnlySpan<byte> secret, ReadOnlySpan<byte> info, Span<byte> into)
    {
        HKDF.Expand(hash, secret, into, info);
        Registers.Clean();
    }

    internal override bool TryEncapsulate(MLKemAlgorithm algorithm, ReadOnlySpan<byte> theirs, Span<byte> ciphertext, Span<byte> secret)
    {
        const int Seed = 32;
        if (!IsKey(theirs[..^Seed]))
            return false;
        using (MLKem key = MLKem.ImportEncapsulationKey(algorithm, theirs))
            key.Encapsulate(ciphertext, secret);
        Registers.CleanFar();
        return true;
    }

    /// <summary>
    /// The check that a server is to do (FIPS 203, 7.2): the key is numbers of 12 bits below 3329, two in each three bytes. The library below takes one that
    /// is not.
    /// </summary>
    private static bool IsKey(ReadOnlySpan<byte> numbers)
    {
        const int Modulus = 3329;
        for (; numbers.Length >= 3; numbers = numbers[3..])
        {
            int first = numbers[0] | ((numbers[1] & 0x0F) << 8), second = (numbers[1] >> 4) | (numbers[2] << 4);
            if (first >= Modulus || second >= Modulus)
                return false;
        }

        return true;
    }

#if NET11_0_OR_GREATER
    private static bool HasX25519 => X25519DiffieHellman.IsSupported;

    internal override bool TryAgreeX25519(ReadOnlySpan<byte> theirs, Span<byte> ours, Span<byte> secret)
    {
        using (X25519DiffieHellman key = X25519DiffieHellman.GenerateKey())
        {
            key.ExportPublicKey(ours);
            try
            {
                key.DeriveRawSecretAgreement(theirs, secret);
            }
            catch (CryptographicException)
            {
                return false;
            }
        }

        bool isOne = secret.ContainsAnyExcept((byte)0);
        Registers.CleanFar();
        return isOne;
    }
#else
    private static bool HasX25519 => false;

    internal override bool TryAgreeX25519(ReadOnlySpan<byte> theirs, Span<byte> ours, Span<byte> secret) => throw new PlatformNotSupportedException("X25519 comes with .NET 11.");
#endif

    // ---- What is kept ---------------------------------------------------------------------------------------------

    internal override TlsSigner NewSigner(X509Certificate2 certificate, TlsSignature signature) => new Signer(certificate, signature);

    private sealed class Cipher(ReadOnlySpan<byte> key) : TlsCipher
    {
        private readonly AesGcm _cipher = new(key, Tag);

        public override void Seal(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> text, Span<byte> into, Span<byte> tag, ReadOnlySpan<byte> shown) => _cipher.Encrypt(nonce, text, into, tag, shown);

        public override bool TryOpen(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> sealedText, ReadOnlySpan<byte> tag, Span<byte> text, ReadOnlySpan<byte> shown)
        {
            try
            {
                _cipher.Decrypt(nonce, sealedText, tag, text, shown);
                return true;
            }
            catch (AuthenticationTagMismatchException)
            {
                return false;
            }
        }

        public override void Dispose() => _cipher.Dispose();
    }

    private sealed class Block : TlsBlock
    {
        private readonly Aes _aes = Aes.Create();
        private readonly ICryptoTransform _transform;
        private readonly byte[] _from = new byte[Length]; // the one form of AES in .NET that makes nothing anew takes arrays

        public Block(ReadOnlySpan<byte> key)
        {
            byte[] copy = key.ToArray();
            _aes.Mode = CipherMode.ECB; // of one block, which is no message
            _aes.Padding = PaddingMode.None;
            _transform = _aes.CreateEncryptor(copy, null);
            CryptographicOperations.ZeroMemory(copy);
        }

        public override void Encrypt(ReadOnlySpan<byte> from, byte[] into)
        {
            from.CopyTo(_from);
            _transform.TransformBlock(_from, 0, Length, into, 0);
        }

        public override void Dispose()
        {
            _transform.Dispose();
            _aes.Dispose();
        }
    }

    private sealed class Hash(HashAlgorithmName hash) : TlsHash
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(hash);

        public override void Add(ReadOnlySpan<byte> bytes) => _hash.AppendData(bytes);

        public override void Current(Span<byte> into) => _hash.GetCurrentHash(into);

        public override void Restart()
        {
            Span<byte> gone = stackalloc byte[KeySchedule.MostHash];
            _hash.GetHashAndReset(gone);
        }

        public override void Dispose() => _hash.Dispose();
    }

    private sealed class Signer(X509Certificate2 certificate, TlsSignature signature) : TlsSigner
    {
        private readonly Idle<IDisposable> _keys = new(); // the same key, for one connection at a time each

#pragma warning disable SYSLIB5006 // it was experimental in .NET 10, and is not in .NET 11
        private IDisposable NewKey() => signature == TlsSignature.MLDsa87 ? certificate.GetMLDsaPrivateKey()! : signature == TlsSignature.EcdsaP384 ? certificate.GetECDsaPrivateKey()! : certificate.GetRSAPrivateKey()!;
#pragma warning restore SYSLIB5006

        public override int Sign(ReadOnlySpan<byte> content, Span<byte> into)
        {
            IDisposable key = _keys.Take() ?? NewKey();
            int length;
            if (key is MLDsa lattice)
            {
                length = lattice.Algorithm.SignatureSizeInBytes;
                lattice.SignData(content, into[..length]);
            }
            else if (!(key is RSA numbers ? numbers.TrySignData(content, into, HashAlgorithmName.SHA256, RSASignaturePadding.Pss, out length)
                : ((ECDsa)key).TrySignData(content, into, HashAlgorithmName.SHA384, DSASignatureFormat.Rfc3279DerSequence, out length)))
            {
                throw new CryptographicException("The certificate cannot sign.");
            }

            _keys.Give(key);
            return length;
        }

        public override void Dispose() => _keys.Dispose();
    }
}
