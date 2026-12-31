using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Evariops.Http.Tls;

namespace Evariops.Http.AwsLc;

/// <summary>What the library says of what went wrong, on the thread that it went wrong on.</summary>
internal static unsafe class Errors
{
    public static void Check(bool isDone)
    {
        if (!isDone)
            Throw();
    }

    private static void Throw()
    {
        const int Length = 256;
        byte* text = stackalloc byte[Length];
        Native.ERR_error_string_n(Native.ERR_get_error(), text, Length);
        Native.ERR_clear_error();
        throw new CryptographicException($"AWS-LC: {Marshal.PtrToStringUTF8((nint)text)}.");
    }

    /// <summary>It was the client's doing, and no error: whoever asks next is not to be told of it. Always false.</summary>
    public static bool Forget()
    {
        Native.ERR_clear_error();
        return false;
    }
}

/// <summary>A hash algorithm, which is there as long as the library is.</summary>
internal sealed class Digest(nint handle, int length)
{
    private static readonly Digest s_sha256 = new(Native.EVP_sha256(), SHA256.HashSizeInBytes), s_sha384 = new(Native.EVP_sha384(), SHA384.HashSizeInBytes);

    public nint Handle => handle;

    public int Length => length;

    public static Digest Of(HashAlgorithmName hash) => hash == HashAlgorithmName.SHA384 ? s_sha384 : hash == HashAlgorithmName.SHA256 ? s_sha256 : throw new NotSupportedException(hash.Name);
}

internal sealed unsafe class AeadCipher : TlsCipher
{
    private static readonly nint s_aes128 = Native.EVP_aead_aes_128_gcm(), s_aes256 = Native.EVP_aead_aes_256_gcm();

    private readonly AeadHandle _context;

    public AeadCipher(ReadOnlySpan<byte> key)
    {
        nint algorithm = key.Length switch { 16 => s_aes128, 32 => s_aes256, _ => throw new ArgumentOutOfRangeException(nameof(key)) };
        fixed (byte* k = key)
            _context = Native.EVP_AEAD_CTX_new(algorithm, k, (nuint)key.Length, Tag);
        Errors.Check(!_context.IsInvalid);
    }

    public override void Seal(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> text, Span<byte> into, Span<byte> tag, ReadOnlySpan<byte> shown)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(nonce.Length, Nonce);
        ArgumentOutOfRangeException.ThrowIfNotEqual(into.Length, text.Length);
        ArgumentOutOfRangeException.ThrowIfNotEqual(tag.Length, Tag);
        fixed (byte* n = nonce, t = text, i = into, g = tag, s = shown)
            Errors.Check(Native.EVP_AEAD_CTX_seal_scatter(_context, i, g, out _, Tag, n, Nonce, t, (nuint)text.Length, null, 0, s, (nuint)shown.Length) == 1);
    }

    public override bool TakesTwo => true;

    public override void SealTwo(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> text, ReadOnlySpan<byte> end, Span<byte> into, ReadOnlySpan<byte> shown)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(nonce.Length, Nonce);
        ArgumentOutOfRangeException.ThrowIfNotEqual(into.Length, text.Length + end.Length + Tag);
        nuint rest = (nuint)(end.Length + Tag); // what is made of the end lies before the tag
        fixed (byte* n = nonce, t = text, e = end, i = into, s = shown)
            Errors.Check(Native.EVP_AEAD_CTX_seal_scatter(_context, i, i + text.Length, out nuint written, rest, n, Nonce, t, (nuint)text.Length, e, (nuint)end.Length, s, (nuint)shown.Length) == 1 && written == rest);
    }

    public override bool TryOpen(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> sealedText, ReadOnlySpan<byte> tag, Span<byte> text, ReadOnlySpan<byte> shown)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(nonce.Length, Nonce);
        ArgumentOutOfRangeException.ThrowIfNotEqual(text.Length, sealedText.Length);
        ArgumentOutOfRangeException.ThrowIfNotEqual(tag.Length, Tag);
        fixed (byte* n = nonce, c = sealedText, t = text, g = tag, s = shown)
        {
            return Native.EVP_AEAD_CTX_open_gather(_context, t, n, Nonce, c, (nuint)sealedText.Length, g, Tag, s, (nuint)shown.Length) == 1
                || Errors.Forget();
        }
    }

    public override void Dispose() => _context.Dispose();
}

internal sealed unsafe class AesBlock : TlsBlock
{
    // struct aes_key_st, of aes.h: the keys of its rounds, and how many these are
    private const int Rounds = 4 * 4 * (14 + 1);
    internal const int ScheduleLength = Rounds + sizeof(uint);

    private byte[]? _schedule = new byte[ScheduleLength]; // null once it is over

    public AesBlock(ReadOnlySpan<byte> key)
    {
        if (key.Length is not (16 or 32))
            throw new ArgumentOutOfRangeException(nameof(key));
        fixed (byte* k = key, s = _schedule)
            Errors.Check(Native.AES_set_encrypt_key(k, (uint)key.Length * 8, s) == 0); // this one says 0 when it is done
    }

    public override void Encrypt(ReadOnlySpan<byte> from, byte[] into)
    {
        byte[] schedule = _schedule ?? throw new ObjectDisposedException(nameof(AesBlock));
        ArgumentOutOfRangeException.ThrowIfNotEqual(from.Length, Length);
        ArgumentOutOfRangeException.ThrowIfLessThan(into.Length, Length);
        fixed (byte* f = &MemoryMarshal.GetReference(from), i = &MemoryMarshal.GetArrayDataReference(into), s = &MemoryMarshal.GetArrayDataReference(schedule)) // none is empty: that was looked at
            Native.AES_encrypt(f, i, s);
    }

    /// <summary>The number of rounds stays, for who might be at it still: the library counts down from it, and from 0 would go through all of the memory, and end the process.</summary>
    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _schedule, null) is { } schedule)
            CryptographicOperations.ZeroMemory(schedule.AsSpan(0, Rounds));
    }
}

internal sealed unsafe class DigestHash : TlsHash
{
    private readonly Digest _digest;
    private readonly DigestHandle _all = Native.EVP_MD_CTX_new(), _now = Native.EVP_MD_CTX_new(); // the second for what is asked on the way

    public DigestHash(Digest digest)
    {
        Errors.Check(!_all.IsInvalid && !_now.IsInvalid);
        _digest = digest;
        Restart();
    }

    public override void Add(ReadOnlySpan<byte> bytes)
    {
        fixed (byte* b = bytes)
            Errors.Check(Native.EVP_DigestUpdate(_all, b, (nuint)bytes.Length) == 1);
    }

    public override void Current(Span<byte> into)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(into.Length, _digest.Length);
        fixed (byte* i = into)
            Errors.Check(Native.EVP_MD_CTX_copy_ex(_now, _all) == 1 && Native.EVP_DigestFinal_ex(_now, i, out _) == 1);
    }

    public override void Restart() => Errors.Check(Native.EVP_DigestInit_ex(_all, _digest.Handle, 0) == 1);

    public override void Dispose()
    {
        _all.Dispose();
        _now.Dispose();
    }
}

/// <summary>By a key that all threads share: to sign changes nothing of it.</summary>
internal sealed unsafe class KeySigner : TlsSigner
{
    private readonly KeyHandle _key;
    private readonly nint _digest; // 0: ML-DSA takes the content itself
    private readonly bool _isRsa;

    public KeySigner(X509Certificate2 certificate, TlsSignature signature)
    {
        _isRsa = signature == TlsSignature.Rsa;
        _digest = signature == TlsSignature.MLDsa87 ? 0 : Digest.Of(_isRsa ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA384).Handle;
        byte[] pkcs8 = Export(certificate, signature);
        fixed (byte* p = pkcs8)
        {
            var bytes = new Native.Bytes { Data = p, Length = (nuint)pkcs8.Length };
            _key = Native.EVP_parse_private_key(ref bytes);
        }

        CryptographicOperations.ZeroMemory(pkcs8);
        Errors.Check(!_key.IsInvalid);
    }

#pragma warning disable SYSLIB5006 // it was experimental in .NET 10, and is not in .NET 11
    private static byte[] Export(X509Certificate2 certificate, TlsSignature signature)
    {
        if (signature == TlsSignature.MLDsa87)
        {
            using MLDsa lattice = certificate.GetMLDsaPrivateKey()!;
            return lattice.ExportPkcs8PrivateKey();
        }

        if (signature == TlsSignature.Rsa)
        {
            using RSA numbers = certificate.GetRSAPrivateKey()!;
            return numbers.ExportPkcs8PrivateKey();
        }

        using ECDsa point = certificate.GetECDsaPrivateKey()!;
        return point.ExportPkcs8PrivateKey();
    }
#pragma warning restore SYSLIB5006

    public override int Sign(ReadOnlySpan<byte> content, Span<byte> into)
    {
        ArgumentOutOfRangeException.ThrowIfZero(into.Length); // nowhere to write means to the library that its length alone is asked for, and it signs nothing
        nuint length = (nuint)into.Length;
        using DigestHandle context = Native.EVP_MD_CTX_new();
        fixed (byte* c = content, i = into)
        {
            Errors.Check(!context.IsInvalid && Native.EVP_DigestSignInit(context, out nint keyContext, _digest, 0, _key) == 1
                && (!_isRsa || (Native.EVP_PKEY_CTX_set_rsa_padding(keyContext, Native.Pss) == 1 && Native.EVP_PKEY_CTX_set_rsa_pss_saltlen(keyContext, Native.AsLongAsDigest) == 1))
                && Native.EVP_DigestSign(context, i, ref length, c, (nuint)content.Length) == 1);
        }

        return (int)length;
    }

    public override void Dispose() => _key.Dispose();
}
