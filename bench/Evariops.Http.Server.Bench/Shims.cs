using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using Evariops.Http.AwsLc;
using Evariops.Http.Crypto.Bench;
using Aws = Evariops.Http.AwsLc.AwsLc;
using HashAlgorithmName = System.Security.Cryptography.HashAlgorithmName;
using Net = System.Security.Cryptography;

namespace Evariops.Http;

/// <summary>
/// Whose cryptography the server has, as long as it runs. What a connection takes by SHA-384 and AES-256 is of the library that was chosen. What it does not, as the first
/// packets of QUIC, which are of AES-128 and SHA-256, is .NET's for all.
/// </summary>
internal static class Chosen
{
    public const string Variable = "EVARIOPS_CRYPTO", DotNet = "dotnet", OpenSsl = "openssl", AwsLc = "aws-lc";

    public static readonly string Name = Environment.GetEnvironmentVariable(Variable) ?? DotNet;
    public static readonly bool IsAwsLc = Name == AwsLc;

    [ThreadStatic] private static ICrypto? t_crypto;

    /// <summary>That of this thread.</summary>
    public static ICrypto Crypto => t_crypto ??= Name switch
    {
        DotNet => new DotNetCrypto(),
        OpenSsl => new OpenSslCrypto(),
        AwsLc => new AwsLcCrypto(),
        _ => throw new NotSupportedException($"There is no cryptography named {Name}."),
    };

    public static bool Has(HashAlgorithmName hash) => hash == HashAlgorithmName.SHA384;
}

internal sealed class AesGcm : IDisposable
{
    private readonly ICipher? _cipher;
    private readonly Net.AesGcm? _short;

    public AesGcm(ReadOnlySpan<byte> key, int tagSizeInBytes)
    {
        if (key.Length == ICipher.KeyLength && tagSizeInBytes == ICipher.Tag)
            _cipher = Chosen.Crypto.NewCipher(key);
        else
            _short = new Net.AesGcm(key, tagSizeInBytes);
    }

    public void Encrypt(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext, Span<byte> tag, ReadOnlySpan<byte> associatedData = default)
    {
        if (_cipher is not null)
            _cipher.Seal(nonce, plaintext, ciphertext, tag, associatedData);
        else
            _short!.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
    }

    public void Decrypt(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, Span<byte> plaintext, ReadOnlySpan<byte> associatedData = default)
    {
        if (_cipher is null)
            _short!.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
        else if (!_cipher.TryOpen(nonce, ciphertext, plaintext, tag, associatedData))
            throw new Net.AuthenticationTagMismatchException();
    }

    public void Dispose()
    {
        _cipher?.Dispose();
        _short?.Dispose();
    }
}

/// <summary>As far as QUIC goes: one block after the other, each by itself.</summary>
internal sealed class Aes : IDisposable
{
    public Net.CipherMode Mode { get; set; }

    public Net.PaddingMode Padding { get; set; }

    public static Aes Create() => new();

    public Net.ICryptoTransform CreateEncryptor(byte[] key, byte[]? iv)
    {
        if (key.Length == ICipher.KeyLength)
            return new Transform(Chosen.Crypto.NewBlock(key));
        using var aes = Net.Aes.Create();
        (aes.Mode, aes.Padding) = (Mode, Padding);
        return aes.CreateEncryptor(key, iv);
    }

    public void Dispose()
    {
    }

    private sealed class Transform(IBlock block) : Net.ICryptoTransform
    {
        public int InputBlockSize => IBlock.Length;

        public int OutputBlockSize => IBlock.Length;

        public bool CanTransformMultipleBlocks => false;

        public bool CanReuseTransform => true;

        public int TransformBlock(byte[] inputBuffer, int inputOffset, int inputCount, byte[] outputBuffer, int outputOffset)
        {
            if ((inputOffset, inputCount, outputOffset) != (0, IBlock.Length, 0))
                throw new NotSupportedException();
            block.Encrypt(inputBuffer, outputBuffer);
            return IBlock.Length;
        }

        public byte[] TransformFinalBlock(byte[] inputBuffer, int inputOffset, int inputCount) => throw new NotSupportedException();

        public void Dispose() => block.Dispose();
    }
}

internal sealed class IncrementalHash : IDisposable
{
    private IHash _hash = Chosen.Crypto.NewHash();

    public static IncrementalHash CreateHash(HashAlgorithmName hashAlgorithm) => Chosen.Has(hashAlgorithm) ? new() : throw new NotSupportedException();

    public void AppendData(ReadOnlySpan<byte> data) => _hash.Add(data);

    public int GetCurrentHash(Span<byte> destination)
    {
        _hash.Current(destination);
        return IHash.Length;
    }

    public int GetHashAndReset(Span<byte> destination)
    {
        _hash.Current(destination);
        _hash.Dispose();
        _hash = Chosen.Crypto.NewHash();
        return IHash.Length;
    }

    public void Dispose() => _hash.Dispose();
}

internal static class HKDF
{
    public static int Extract(HashAlgorithmName hashAlgorithmName, ReadOnlySpan<byte> ikm, ReadOnlySpan<byte> salt, Span<byte> prk)
    {
        if (!Chosen.Has(hashAlgorithmName))
            return Net.HKDF.Extract(hashAlgorithmName, ikm, salt, prk);
        Chosen.Crypto.Extract(ikm, salt, prk);
        return IHash.Length;
    }

    public static void Expand(HashAlgorithmName hashAlgorithmName, ReadOnlySpan<byte> prk, Span<byte> output, ReadOnlySpan<byte> info)
    {
        if (Chosen.Has(hashAlgorithmName))
            Chosen.Crypto.Expand(prk, info, output);
        else
            Net.HKDF.Expand(hashAlgorithmName, prk, output, info);
    }
}

internal static class CryptographicOperations
{
    public static byte[] HashData(HashAlgorithmName hashAlgorithm, ReadOnlySpan<byte> source) => Net.CryptographicOperations.HashData(hashAlgorithm, source);

    public static int HmacData(HashAlgorithmName hashAlgorithm, ReadOnlySpan<byte> key, ReadOnlySpan<byte> source, Span<byte> destination)
    {
        if (!Chosen.Has(hashAlgorithm))
            return Net.CryptographicOperations.HmacData(hashAlgorithm, key, source, destination);
        Chosen.Crypto.Hmac(key, source, destination);
        return IHash.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool FixedTimeEquals(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) => Net.CryptographicOperations.FixedTimeEquals(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ZeroMemory(Span<byte> buffer) => Net.CryptographicOperations.ZeroMemory(buffer);
}

// ---- What only AWS-LC has beside .NET: OpenSSL is slow at these by itself, whoever calls it ----------------------------

internal sealed class MLKem : IDisposable
{
    private readonly Net.MLKem? _key;
    private readonly byte[]? _bytes;
    private readonly KemAlgorithm _algorithm;

    private MLKem(Net.MLKemAlgorithm algorithm, ReadOnlySpan<byte> source)
    {
        if (Chosen.IsAwsLc)
            (_algorithm, _bytes) = (algorithm == Net.MLKemAlgorithm.MLKem768 ? KemAlgorithm.MlKem768 : KemAlgorithm.MlKem1024, source.ToArray());
        else
            _key = Net.MLKem.ImportEncapsulationKey(algorithm, source);
    }

    public static bool IsSupported => Net.MLKem.IsSupported;

    public static MLKem ImportEncapsulationKey(Net.MLKemAlgorithm algorithm, ReadOnlySpan<byte> source) => new(algorithm, source);

    public void Encapsulate(Span<byte> ciphertext, Span<byte> sharedSecret)
    {
        if (_bytes is not null)
            Aws.Encapsulate(_algorithm, _bytes, ciphertext, sharedSecret);
        else
            _key!.Encapsulate(ciphertext, sharedSecret);
    }

    public void Dispose() => _key?.Dispose();
}

internal sealed class X25519DiffieHellman : IDisposable
{
    private readonly Net.X25519DiffieHellman? _key;
    private readonly byte[] _public = [], _private = [];

    private X25519DiffieHellman()
    {
        if (!Chosen.IsAwsLc)
        {
            _key = Net.X25519DiffieHellman.GenerateKey();
            return;
        }

        (_public, _private) = (new byte[32], new byte[32]);
        Aws.MakeX25519(_public, _private);
    }

    public static bool IsSupported => Net.X25519DiffieHellman.IsSupported;

    public static X25519DiffieHellman GenerateKey() => new();

    public void ExportPublicKey(Span<byte> destination)
    {
        if (_key is not null)
            _key.ExportPublicKey(destination);
        else
            _public.CopyTo(destination);
    }

    public void DeriveRawSecretAgreement(ReadOnlySpan<byte> otherPartyPublicKey, Span<byte> destination)
    {
        if (_key is not null)
            _key.DeriveRawSecretAgreement(otherPartyPublicKey, destination);
        else
            Aws.AgreeX25519(_private, otherPartyPublicKey, destination);
    }

    public void Dispose()
    {
        _key?.Dispose();
        Net.CryptographicOperations.ZeroMemory(_private);
    }
}

internal sealed class MLDsa(Net.MLDsa key) : IDisposable
{
    private AwsLcSigner? _signer;

    public static bool IsSupported => Net.MLDsa.IsSupported;

    public Net.MLDsaAlgorithm Algorithm => key.Algorithm;

    public static implicit operator MLDsa?(Net.MLDsa? key) => key is null ? null : new(key);

    public void SignData(ReadOnlySpan<byte> data, Span<byte> destination)
    {
        if (Chosen.IsAwsLc)
            (_signer ??= new AwsLcSigner(key.ExportPkcs8PrivateKey(), hashes: false)).Sign(data, destination);
        else
            key.SignData(data, destination);
    }

    public void Dispose()
    {
        _signer?.Dispose();
        key.Dispose();
    }
}

internal sealed class ECDsa(Net.ECDsa key) : IDisposable
{
    private AwsLcSigner? _signer;

    public Net.ECParameters ExportParameters(bool includePrivateParameters) => key.ExportParameters(includePrivateParameters);

    public bool TrySignData(ReadOnlySpan<byte> data, Span<byte> destination, HashAlgorithmName hashAlgorithm, Net.DSASignatureFormat signatureFormat, out int bytesWritten)
    {
        if (!Chosen.IsAwsLc || !Chosen.Has(hashAlgorithm) || signatureFormat != Net.DSASignatureFormat.Rfc3279DerSequence)
            return key.TrySignData(data, destination, hashAlgorithm, signatureFormat, out bytesWritten);
        bytesWritten = (_signer ??= new AwsLcSigner(key.ExportPkcs8PrivateKey(), hashes: true)).Sign(data, destination);
        return true;
    }

    public void Dispose()
    {
        _signer?.Dispose();
        key.Dispose();
    }
}

internal static class Certificates
{
    public static ECDsa? GetECDsaPublicKey(this X509Certificate2 certificate) => ECDsaCertificateExtensions.GetECDsaPublicKey(certificate) is { } key ? new(key) : null;

    public static ECDsa? GetECDsaPrivateKey(this X509Certificate2 certificate) => ECDsaCertificateExtensions.GetECDsaPrivateKey(certificate) is { } key ? new(key) : null;
}
