using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Evariops.Http.Tls;
using Microsoft.Win32.SafeHandles;

namespace Evariops.Http.AwsLc;

/// <summary>What is called of <c>libcrypto</c>, as <c>include/openssl</c> of AWS-LC declares it: <c>aead.h</c>, <c>hkdf.h</c>, <c>hmac.h</c>, <c>digest.h</c>, <c>evp.h</c>, <c>aes.h</c> and <c>curve25519.h</c>.</summary>
internal static unsafe partial class Native
{
    public const string Library = "awslc"; // libawslc.so: libcrypto is also what OpenSSL is called

    public const int MlKem768 = 989, MlKem1024 = 990; // nid.h
    public const int Pss = 6, AsLongAsDigest = -1;    // rsa.h: RSA_PKCS1_PSS_PADDING, RSA_PSS_SALTLEN_DIGEST

    /// <summary>CBS, of bytestring.h: bytes to be read.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Bytes
    {
        public byte* Data;
        public nuint Length;
    }

    [LibraryImport(Library)] public static partial byte* awslc_version_string();
    [LibraryImport(Library)] public static partial uint ERR_get_error();
    [LibraryImport(Library)] public static partial void ERR_clear_error();
    [LibraryImport(Library)] public static partial byte* ERR_error_string_n(uint error, byte* into, nuint length);

    [LibraryImport(Library)] public static partial nint EVP_aead_aes_128_gcm();
    [LibraryImport(Library)] public static partial nint EVP_aead_aes_256_gcm();
    [LibraryImport(Library)] public static partial void EVP_AEAD_CTX_free(nint context);

    [LibraryImport(Library)] public static partial nint EVP_sha256();
    [LibraryImport(Library)] public static partial nint EVP_sha384();
    [LibraryImport(Library)] public static partial DigestHandle EVP_MD_CTX_new();
    [LibraryImport(Library)] public static partial void EVP_MD_CTX_free(nint context);
    [LibraryImport(Library)] public static partial int EVP_DigestInit_ex(DigestHandle context, nint digest, nint engine);
    [LibraryImport(Library)] public static partial int EVP_DigestUpdate(DigestHandle context, byte* bytes, nuint length);
    [LibraryImport(Library)] public static partial int EVP_DigestFinal_ex(DigestHandle context, byte* into, out uint length);
    [LibraryImport(Library)] public static partial int EVP_MD_CTX_copy_ex(DigestHandle into, DigestHandle from);

    [LibraryImport(Library)] public static partial KeyHandle EVP_PKEY_kem_new_raw_public_key(int algorithm, byte* key, nuint length);
    [LibraryImport(Library)] public static partial void EVP_PKEY_free(nint key);
    [LibraryImport(Library)] public static partial KeyContextHandle EVP_PKEY_CTX_new(KeyHandle key, nint engine);
    [LibraryImport(Library)] public static partial void EVP_PKEY_CTX_free(nint context);
    [LibraryImport(Library)] public static partial int EVP_DigestSignInit(DigestHandle context, out nint keyContext, nint digest, nint engine, KeyHandle key); // that context goes with the other
    [LibraryImport(Library)] public static partial int EVP_PKEY_CTX_set_rsa_padding(nint keyContext, int padding);
    [LibraryImport(Library)] public static partial int EVP_PKEY_CTX_set_rsa_pss_saltlen(nint keyContext, int length);

    // ---- What has keys and secrets ------------------------------------------------------------------------------
    // Only these call it, and clean the registers behind it: nobody can call it and forget to

    public static AeadHandle EVP_AEAD_CTX_new(nint aead, byte* key, nuint keyLength, nuint tagLength)
    {
        var context = new AeadHandle();
        nint made = Unclean.EVP_AEAD_CTX_new(aead, key, keyLength, tagLength);
        Registers.Clean();
        Marshal.InitHandle(context, made);
        return context;
    }

    public static int EVP_AEAD_CTX_seal_scatter(AeadHandle context, byte* into, byte* tag, out nuint tagLength, nuint mostTag, byte* nonce, nuint nonceLength, byte* text, nuint length, byte* more, nuint moreLength, byte* shown, nuint shownLength)
    {
        bool isHeld = false, areLeft = Registers.HaveKeysOfAes;
        try
        {
            context.DangerousAddRef(ref isHeld);
            int isDone = Unclean.EVP_AEAD_CTX_seal_scatter(context.DangerousGetHandle(), into, tag, out tagLength, mostTag, nonce, nonceLength, text, length, more, moreLength, shown, shownLength);
            if (areLeft)
                Registers.Clean();
            return isDone;
        }
        finally
        {
            if (isHeld)
                context.DangerousRelease();
        }
    }

    public static int EVP_AEAD_CTX_open_gather(AeadHandle context, byte* into, byte* nonce, nuint nonceLength, byte* text, nuint length, byte* tag, nuint tagLength, byte* shown, nuint shownLength)
    {
        bool isHeld = false, areLeft = Registers.HaveKeysOfAes;
        try
        {
            context.DangerousAddRef(ref isHeld);
            int isDone = Unclean.EVP_AEAD_CTX_open_gather(context.DangerousGetHandle(), into, nonce, nonceLength, text, length, tag, tagLength, shown, shownLength);
            if (areLeft)
                Registers.Clean();
            return isDone;
        }
        finally
        {
            if (isHeld)
                context.DangerousRelease();
        }
    }

    public static int AES_set_encrypt_key(byte* key, uint bits, byte* schedule)
    {
        int isWrong = Unclean.AES_set_encrypt_key(key, bits, schedule);
        Registers.Clean();
        return isWrong;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] // it takes some nanoseconds, for each packet
    public static void AES_encrypt(byte* from, byte* into, byte* schedule)
    {
        bool areLeft = Registers.HaveKeysOfAes;
        Unclean.AES_encrypt(from, into, schedule);
        if (areLeft)
            Registers.Clean();
    }

    public static byte* HMAC(nint digest, byte* key, nuint keyLength, byte* bytes, nuint length, byte* into, out uint intoLength)
    {
        byte* made = Unclean.HMAC(digest, key, keyLength, bytes, length, into, out intoLength);
        Registers.Clean();
        return made;
    }

    public static int HKDF_extract(byte* into, out nuint intoLength, nint digest, byte* secret, nuint secretLength, byte* salt, nuint saltLength)
    {
        int isDone = Unclean.HKDF_extract(into, out intoLength, digest, secret, secretLength, salt, saltLength);
        Registers.Clean();
        return isDone;
    }

    public static int HKDF_expand(byte* into, nuint intoLength, nint digest, byte* secret, nuint secretLength, byte* info, nuint infoLength)
    {
        int isDone = Unclean.HKDF_expand(into, intoLength, digest, secret, secretLength, info, infoLength);
        Registers.Clean();
        return isDone;
    }

    public static void X25519_keypair(byte* publicKey, byte* privateKey)
    {
        Unclean.X25519_keypair(publicKey, privateKey);
        Registers.Clean();
    }

    public static int X25519(byte* secret, byte* privateKey, byte* theirs)
    {
        int isDone = Unclean.X25519(secret, privateKey, theirs);
        Registers.Clean();
        return isDone;
    }

    /// <summary>By a context that the caller has alone, and ends later.</summary>
    public static int EVP_PKEY_encapsulate(KeyContextHandle context, byte* ciphertext, ref nuint ciphertextLength, byte* secret, ref nuint secretLength)
    {
        int isDone = Unclean.EVP_PKEY_encapsulate(context.DangerousGetHandle(), ciphertext, ref ciphertextLength, secret, ref secretLength);
        Registers.Clean();
        GC.KeepAlive(context);
        return isDone;
    }

    public static KeyHandle EVP_parse_private_key(ref Bytes pkcs8)
    {
        var key = new KeyHandle();
        nint read = Unclean.EVP_parse_private_key(ref pkcs8);
        Registers.Clean();
        Marshal.InitHandle(key, read);
        return key;
    }

    /// <summary>By a context that the caller has alone, and ends later.</summary>
    public static int EVP_DigestSign(DigestHandle context, byte* signature, ref nuint signatureLength, byte* bytes, nuint length)
    {
        int isDone = Unclean.EVP_DigestSign(context.DangerousGetHandle(), signature, ref signatureLength, bytes, length);
        Registers.Clean();
        GC.KeepAlive(context);
        return isDone;
    }

    /// <summary>What comes back with a secret in the registers, or part of a key. Its handles are numbers: to give back a <see cref="SafeHandle"/> is a call, which would come before they are cleaned.</summary>
    private static partial class Unclean
    {
        [LibraryImport(Library)] public static partial nint EVP_AEAD_CTX_new(nint aead, byte* key, nuint keyLength, nuint tagLength);
        [LibraryImport(Library)] public static partial int EVP_AEAD_CTX_seal_scatter(nint context, byte* into, byte* tag, out nuint tagLength, nuint mostTag, byte* nonce, nuint nonceLength, byte* text, nuint length, byte* more, nuint moreLength, byte* shown, nuint shownLength);
        [LibraryImport(Library)] public static partial int EVP_AEAD_CTX_open_gather(nint context, byte* into, byte* nonce, nuint nonceLength, byte* text, nuint length, byte* tag, nuint tagLength, byte* shown, nuint shownLength);
        [LibraryImport(Library)] public static partial int AES_set_encrypt_key(byte* key, uint bits, byte* schedule);
        [LibraryImport(Library)] public static partial void AES_encrypt(byte* from, byte* into, byte* schedule);
        [LibraryImport(Library)] public static partial byte* HMAC(nint digest, byte* key, nuint keyLength, byte* bytes, nuint length, byte* into, out uint intoLength);
        [LibraryImport(Library)] public static partial int HKDF_extract(byte* into, out nuint intoLength, nint digest, byte* secret, nuint secretLength, byte* salt, nuint saltLength);
        [LibraryImport(Library)] public static partial int HKDF_expand(byte* into, nuint intoLength, nint digest, byte* secret, nuint secretLength, byte* info, nuint infoLength);
        [LibraryImport(Library)] public static partial void X25519_keypair(byte* publicKey, byte* privateKey);
        [LibraryImport(Library)] public static partial int X25519(byte* secret, byte* privateKey, byte* theirs);
        [LibraryImport(Library)] public static partial int EVP_PKEY_encapsulate(nint context, byte* ciphertext, ref nuint ciphertextLength, byte* secret, ref nuint secretLength);
        [LibraryImport(Library)] public static partial nint EVP_parse_private_key(ref Bytes pkcs8);
        [LibraryImport(Library)] public static partial int EVP_DigestSign(nint context, byte* signature, ref nuint signatureLength, byte* bytes, nuint length);
    }
}

internal sealed class AeadHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
{
    protected override bool ReleaseHandle()
    {
        Native.EVP_AEAD_CTX_free(handle);
        return true;
    }
}

internal sealed class DigestHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
{
    protected override bool ReleaseHandle()
    {
        Native.EVP_MD_CTX_free(handle);
        return true;
    }
}

internal sealed class KeyHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
{
    protected override bool ReleaseHandle()
    {
        Native.EVP_PKEY_free(handle);
        return true;
    }
}

internal sealed class KeyContextHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
{
    protected override bool ReleaseHandle()
    {
        Native.EVP_PKEY_CTX_free(handle);
        return true;
    }
}
