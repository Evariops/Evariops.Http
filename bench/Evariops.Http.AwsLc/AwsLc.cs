using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Evariops.Http.AwsLc;

/// <summary>The keys that a client sends, to be told a secret under them.</summary>
public enum KemAlgorithm
{
    MlKem768,
    MlKem1024,
}

/// <summary>What a connection takes of cryptography at once, by AWS-LC. What is kept from one call to the next has a class of its own.</summary>
public static unsafe class AwsLc
{
    /// <summary>The bytes of SHA-384, which every hash is here.</summary>
    public const int HashLength = 48;

    private const int X25519Length = 32;

    internal static readonly nint Sha384 = Native.EVP_sha384();

    /// <summary>Whether the library is beside the program. It is made by <c>dotnet build bench/Evariops.Http.AwsLc -t:BuildAwsLc</c>.</summary>
    public static bool IsThere
    {
        get
        {
            if (!NativeLibrary.TryLoad("awslc", typeof(AwsLc).Assembly, DllImportSearchPath.AssemblyDirectory, out nint library))
                return false;
            NativeLibrary.Free(library);
            return true;
        }
    }

    /// <summary>The version, as the library says it.</summary>
    public static string Version => Marshal.PtrToStringUTF8((nint)Native.awslc_version_string())!;

    internal static void Check(bool isDone)
    {
        if (isDone)
            return;
        byte* text = stackalloc byte[256];
        Native.ERR_error_string_n(Native.ERR_get_error(), text, 256);
        Native.ERR_clear_error();
        throw new CryptographicException(Marshal.PtrToStringUTF8((nint)text));
    }

    public static void Hmac(ReadOnlySpan<byte> key, ReadOnlySpan<byte> bytes, Span<byte> into)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(into.Length, HashLength);
        fixed (byte* k = key, b = bytes, i = into)
            Check(Native.HMAC(Sha384, k, (nuint)key.Length, b, (nuint)bytes.Length, i, out _) != null);
    }

    /// <summary>HKDF-Extract (RFC 5869, 2.2).</summary>
    public static void Extract(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> salt, Span<byte> into)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(into.Length, HashLength);
        fixed (byte* s = secret, t = salt, i = into)
            Check(Native.HKDF_extract(i, out _, Sha384, s, (nuint)secret.Length, t, (nuint)salt.Length) == 1);
    }

    /// <summary>HKDF-Expand (RFC 5869, 2.3).</summary>
    public static void Expand(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> info, Span<byte> into)
    {
        fixed (byte* s = secret, n = info, i = into)
            Check(Native.HKDF_expand(i, (nuint)into.Length, Sha384, s, (nuint)secret.Length, n, (nuint)info.Length) == 1);
    }

    /// <summary>Makes a secret for who has the other half of <paramref name="key"/>, and what tells it to them.</summary>
    public static void Encapsulate(KemAlgorithm algorithm, ReadOnlySpan<byte> key, Span<byte> ciphertext, Span<byte> secret)
    {
        nuint ciphertextLength = (nuint)ciphertext.Length, secretLength = (nuint)secret.Length;
        fixed (byte* k = key, c = ciphertext, s = secret)
        {
            using KeyHandle theirs = Native.EVP_PKEY_kem_new_raw_public_key(algorithm == KemAlgorithm.MlKem768 ? Native.MlKem768 : Native.MlKem1024, k, (nuint)key.Length);
            Check(!theirs.IsInvalid);
            using KeyContextHandle context = Native.EVP_PKEY_CTX_new(theirs, 0);
            Check(!context.IsInvalid && Native.EVP_PKEY_encapsulate(context, c, ref ciphertextLength, s, ref secretLength) == 1);
        }
    }

    /// <summary>Makes a key of X25519, both halves of 32 bytes.</summary>
    public static void MakeX25519(Span<byte> publicKey, Span<byte> privateKey)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(publicKey.Length, X25519Length);
        ArgumentOutOfRangeException.ThrowIfNotEqual(privateKey.Length, X25519Length);
        fixed (byte* o = publicKey, k = privateKey)
            Native.X25519_keypair(o, k);
    }

    /// <summary>The secret that a key has with that of somebody else.</summary>
    /// <exception cref="CryptographicException">Theirs makes the same secret with any other.</exception>
    public static void AgreeX25519(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> theirs, Span<byte> secret)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(privateKey.Length, X25519Length);
        ArgumentOutOfRangeException.ThrowIfNotEqual(theirs.Length, X25519Length);
        ArgumentOutOfRangeException.ThrowIfNotEqual(secret.Length, X25519Length);
        fixed (byte* k = privateKey, t = theirs, s = secret)
            Check(Native.X25519(s, k, t) == 1);
    }
}

/// <summary>AES-256-GCM under one key, which any number of threads may use at once. What goes in may lie where what comes out goes, or elsewhere, and not half in it.</summary>
public sealed unsafe class AwsLcAesGcm : IDisposable
{
    public const int KeyLength = 32, Nonce = 12, Tag = 16;

    private static readonly nint s_algorithm = Native.EVP_aead_aes_256_gcm();
    private readonly AeadHandle _context;

    public AwsLcAesGcm(ReadOnlySpan<byte> key)
    {
        fixed (byte* k = key)
            _context = Native.EVP_AEAD_CTX_new(s_algorithm, k, (nuint)key.Length, Tag);
        AwsLc.Check(!_context.IsInvalid);
    }

    /// <param name="nonce">Never the same twice under a key.</param>
    /// <param name="text">What becomes unreadable.</param>
    /// <param name="into">Where it does: as many bytes.</param>
    /// <param name="tag">What shows later that nothing was changed.</param>
    /// <param name="shown">What everybody may read, and nobody change.</param>
    public void Seal(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> text, Span<byte> into, Span<byte> tag, ReadOnlySpan<byte> shown)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(into.Length, text.Length);
        fixed (byte* n = nonce, t = text, i = into, g = tag, s = shown)
            AwsLc.Check(Native.EVP_AEAD_CTX_seal_scatter(_context, i, g, out _, (nuint)tag.Length, n, (nuint)nonce.Length, t, (nuint)text.Length, null, 0, s, (nuint)shown.Length) == 1);
    }

    /// <summary>False when it is not what was sealed. The text is lost then.</summary>
    public bool TryOpen(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> text, Span<byte> into, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> shown)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(into.Length, text.Length);
        fixed (byte* n = nonce, t = text, i = into, g = tag, s = shown)
        {
            if (Native.EVP_AEAD_CTX_open_gather(_context, i, n, (nuint)nonce.Length, t, (nuint)text.Length, g, (nuint)tag.Length, s, (nuint)shown.Length) == 1)
                return true;
        }

        Native.ERR_clear_error(); // it would be told to the next who asks, on this thread
        return false;
    }

    public void Dispose() => _context.Dispose();
}

/// <summary>AES-256 of one block, as QUIC hides the numbers of its packets.</summary>
public sealed unsafe class AwsLcBlock : IDisposable
{
    private const int Block = 16, ScheduleLength = 4 * 4 * (14 + 1) + 4; // struct aes_key_st

    private readonly byte[] _schedule = new byte[ScheduleLength];

    public AwsLcBlock(ReadOnlySpan<byte> key)
    {
        fixed (byte* k = key, s = _schedule)
            AwsLc.Check(Native.AES_set_encrypt_key(k, (uint)key.Length * 8, s) == 0); // this one says 0 when it is done
    }

    public void Encrypt(ReadOnlySpan<byte> from, Span<byte> into)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(from.Length, Block);
        ArgumentOutOfRangeException.ThrowIfLessThan(into.Length, Block);
        fixed (byte* f = from, i = into, s = _schedule)
            Native.AES_encrypt(f, i, s);
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(_schedule);
}

/// <summary>SHA-384 of what comes piece by piece, and that is asked for on the way. One thread at a time.</summary>
public sealed unsafe class AwsLcHash : IDisposable
{
    private readonly DigestHandle _all = Native.EVP_MD_CTX_new(), _now = Native.EVP_MD_CTX_new();

    public AwsLcHash() => AwsLc.Check(!_all.IsInvalid && !_now.IsInvalid && Native.EVP_DigestInit_ex(_all, AwsLc.Sha384, 0) == 1);

    public void Add(ReadOnlySpan<byte> bytes)
    {
        fixed (byte* b = bytes)
            AwsLc.Check(Native.EVP_DigestUpdate(_all, b, (nuint)bytes.Length) == 1);
    }

    /// <summary>The hash of all that has come. More may.</summary>
    public void Current(Span<byte> into)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(into.Length, AwsLc.HashLength);
        fixed (byte* i = into)
            AwsLc.Check(Native.EVP_MD_CTX_copy_ex(_now, _all) == 1 && Native.EVP_DigestFinal_ex(_now, i, out _) == 1);
    }

    public void Dispose()
    {
        _all.Dispose();
        _now.Dispose();
    }
}

/// <summary>The private key of a certificate, of ML-DSA or of ECDSA, which any number of threads may use at once.</summary>
public sealed unsafe class AwsLcSigner : IDisposable
{
    private readonly KeyHandle _key;
    private readonly nint _digest;

    /// <param name="pkcs8">The key.</param>
    /// <param name="hashes">Whether what is signed is its SHA-384, as by ECDSA. ML-DSA takes the content itself.</param>
    public AwsLcSigner(ReadOnlySpan<byte> pkcs8, bool hashes)
    {
        _digest = hashes ? AwsLc.Sha384 : 0;
        fixed (byte* p = pkcs8)
        {
            var bytes = new Native.Bytes { Data = p, Length = (nuint)pkcs8.Length };
            _key = Native.EVP_parse_private_key(ref bytes);
        }

        AwsLc.Check(!_key.IsInvalid);
    }

    /// <summary>Signs, and gives the bytes of the signature.</summary>
    public int Sign(ReadOnlySpan<byte> content, Span<byte> into)
    {
        nuint length = (nuint)into.Length;
        using DigestHandle context = Native.EVP_MD_CTX_new();
        fixed (byte* c = content, i = into)
            AwsLc.Check(!context.IsInvalid && Native.EVP_DigestSignInit(context, 0, _digest, 0, _key) == 1 && Native.EVP_DigestSign(context, i, ref length, c, (nuint)content.Length) == 1);
        return (int)length;
    }

    public void Dispose() => _key.Dispose();
}
