using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Evariops.Http.AwsLc;

namespace Evariops.Http.Tls;

/// <summary>
/// The algorithms of AWS-LC (https://github.com/aws/aws-lc), that this library brings with it and calls directly:
/// <c>new HttpServerOptions { Cryptography = AwsLcCryptography.Instance }</c>.
/// </summary>
/// <remarks>The system does not renew it, as it does its OpenSSL: a flaw of AWS-LC is mended by another version of this library.</remarks>
public sealed unsafe class AwsLcCryptography : TlsCryptography
{
    /// <summary>The version that this was written for (AwsLc.targets), as the library says it. The sizes and the numbers of <see cref="Native"/> are its own: another might write past what it is given.</summary>
    private static readonly string s_wanted = "AWS-LC " + typeof(Native).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(static a => a.Key == "AwsLcVersion").Value;

    /// <summary>Looked for once, by who asks first.</summary>
    private static class There
    {
        // By its name alone, as the calls find it: beside the program, or where its package has it for this system
        public static readonly string? Version = NativeLibrary.TryLoad(Native.Library, typeof(Native).Assembly, null, out _) ? Marshal.PtrToStringUTF8((nint)Native.awslc_version_string()) : null;
    }

    private AwsLcCryptography()
    {
    }

    /// <summary>The one there is. A server that has it does not start where <see cref="IsSupported"/> is false.</summary>
    public static AwsLcCryptography Instance { get; } = new();

    /// <summary>Whether AWS-LC is there for this system, in the very version that this library was written for: Linux, with glibc or with musl, and Windows, on x64 and on arm64.</summary>
    public static bool IsSupported => There.Version == s_wanted;

    /// <summary>The version of AWS-LC that is there, as it says it itself, or null when there is none.</summary>
    public static string? Version => There.Version;

    /// <inheritdoc/>
    /// <remarks>It has them all, with .NET 10 too. The certificates are read by .NET, that knows those of ML-DSA with OpenSSL 3.5 alone, or with an up-to-date Windows 11 or Server 2025.</remarks>
    public override bool Supports(TlsKeyExchanges keyExchanges) => IsSupported;

    internal override string Lacks => Version is null ? $"AWS-LC is not there for this system ({RuntimeInformation.RuntimeIdentifier})."
        : $"The library that is there is {Version}, and this is for {s_wanted} alone.";

    internal override TlsCipher NewCipher(ReadOnlySpan<byte> key) => new AeadCipher(key);

    internal override TlsBlock NewBlock(ReadOnlySpan<byte> key) => new AesBlock(key);

    internal override TlsHash NewHash(HashAlgorithmName hash) => new DigestHash(Digest.Of(hash));

    internal override TlsSigner NewSigner(X509Certificate2 certificate, TlsSignature signature) => new KeySigner(certificate, signature);

    // ---- What keeps nothing -------------------------------------------------------------------------------------

    internal override void Hmac(HashAlgorithmName hash, ReadOnlySpan<byte> key, ReadOnlySpan<byte> bytes, Span<byte> into)
    {
        Digest digest = Digest.Of(hash);
        ArgumentOutOfRangeException.ThrowIfLessThan(into.Length, digest.Length);
        fixed (byte* k = key, b = bytes, i = into)
            Errors.Check(Native.HMAC(digest.Handle, k, (nuint)key.Length, b, (nuint)bytes.Length, i, out _) != null);
    }

    internal override void Extract(HashAlgorithmName hash, ReadOnlySpan<byte> secret, ReadOnlySpan<byte> salt, Span<byte> into)
    {
        Digest digest = Digest.Of(hash);
        ArgumentOutOfRangeException.ThrowIfLessThan(into.Length, digest.Length);
        fixed (byte* s = secret, t = salt, i = into)
            Errors.Check(Native.HKDF_extract(i, out _, digest.Handle, s, (nuint)secret.Length, t, (nuint)salt.Length) == 1);
    }

    internal override void Expand(HashAlgorithmName hash, ReadOnlySpan<byte> secret, ReadOnlySpan<byte> info, Span<byte> into)
    {
        fixed (byte* s = secret, n = info, i = into)
            Errors.Check(Native.HKDF_expand(i, (nuint)into.Length, Digest.Of(hash).Handle, s, (nuint)secret.Length, n, (nuint)info.Length) == 1);
    }

    internal override bool TryEncapsulate(MLKemAlgorithm algorithm, ReadOnlySpan<byte> theirs, Span<byte> ciphertext, Span<byte> secret)
    {
        int id = algorithm == MLKemAlgorithm.MLKem768 ? Native.MlKem768 : algorithm == MLKemAlgorithm.MLKem1024 ? Native.MlKem1024 : throw new NotSupportedException(algorithm.Name);
        ArgumentOutOfRangeException.ThrowIfLessThan(ciphertext.Length, algorithm.CiphertextSizeInBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(secret.Length, algorithm.SharedSecretSizeInBytes);
        nuint ciphertextLength = (nuint)ciphertext.Length, secretLength = (nuint)secret.Length;
        fixed (byte* t = theirs, c = ciphertext, s = secret)
        {
            using KeyHandle key = Native.EVP_PKEY_kem_new_raw_public_key(id, t, (nuint)theirs.Length);
            if (key.IsInvalid)
                return Errors.Forget();
            using KeyContextHandle context = Native.EVP_PKEY_CTX_new(key, 0);
            Errors.Check(!context.IsInvalid);
            return Native.EVP_PKEY_encapsulate(context, c, ref ciphertextLength, s, ref secretLength) == 1 || Errors.Forget(); // it is here that it looks at the key
        }
    }

    internal override bool TryAgreeX25519(ReadOnlySpan<byte> theirs, Span<byte> ours, Span<byte> secret)
    {
        const int Length = 32;
        ArgumentOutOfRangeException.ThrowIfNotEqual(theirs.Length, Length);
        ArgumentOutOfRangeException.ThrowIfNotEqual(ours.Length, Length);
        ArgumentOutOfRangeException.ThrowIfNotEqual(secret.Length, Length);
        byte* key = stackalloc byte[Length];
        fixed (byte* t = theirs, o = ours, s = secret)
        {
            Native.X25519_keypair(o, key);
            bool isAgreed = Native.X25519(s, key, t) == 1;
            CryptographicOperations.ZeroMemory(new Span<byte>(key, Length));
            return isAgreed || Errors.Forget();
        }
    }
}
