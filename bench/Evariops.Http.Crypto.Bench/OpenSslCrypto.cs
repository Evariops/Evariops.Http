namespace Evariops.Http.Crypto.Bench;

using System.Runtime.InteropServices;
using System.Security.Cryptography;

/// <summary>
/// The OpenSSL that .NET uses, called without .NET between, and with nothing made anew that can be kept. It tells what comes of a library and what of the way to it, and
/// is no more than that: one thread at a time, and handles that nobody guards. Signatures and exchanges of keys take too long for the way to them to count.
/// </summary>
internal sealed unsafe partial class OpenSslCrypto : ICrypto
{
    private const string Library = "libcrypto.so.3";
    private const int GetTag = 0x10, SetTag = 0x11, Utf8 = 4;

    [LibraryImport(Library)] private static partial byte* OpenSSL_version(int what);
    [LibraryImport(Library)] private static partial nint EVP_CIPHER_fetch(nint context, byte* name, byte* properties);
    [LibraryImport(Library)] private static partial nint EVP_CIPHER_CTX_new();
    [LibraryImport(Library)] private static partial void EVP_CIPHER_CTX_free(nint context);
    [LibraryImport(Library)] private static partial int EVP_CIPHER_CTX_ctrl(nint context, int command, int number, byte* bytes);
    [LibraryImport(Library)] private static partial int EVP_CIPHER_CTX_set_padding(nint context, int isPadded);
    [LibraryImport(Library)] private static partial int EVP_CipherInit_ex2(nint context, nint cipher, byte* key, byte* nonce, int seals, nint parameters);
    [LibraryImport(Library)] private static partial int EVP_CipherUpdate(nint context, byte* into, out int written, byte* from, int length);
    [LibraryImport(Library)] private static partial int EVP_CipherFinal_ex(nint context, byte* into, out int written);
    [LibraryImport(Library)] private static partial nint EVP_MD_fetch(nint context, byte* name, byte* properties);
    [LibraryImport(Library)] private static partial nint EVP_MD_CTX_new();
    [LibraryImport(Library)] private static partial void EVP_MD_CTX_free(nint context);
    [LibraryImport(Library)] private static partial int EVP_DigestInit_ex2(nint context, nint digest, nint parameters);
    [LibraryImport(Library)] private static partial int EVP_DigestUpdate(nint context, byte* bytes, nuint length);
    [LibraryImport(Library)] private static partial int EVP_DigestFinal_ex(nint context, byte* into, out uint length);
    [LibraryImport(Library)] private static partial int EVP_MD_CTX_copy_ex(nint into, nint from);
    [LibraryImport(Library)] private static partial nint EVP_MAC_fetch(nint context, byte* name, byte* properties);
    [LibraryImport(Library)] private static partial nint EVP_MAC_CTX_new(nint mac);
    [LibraryImport(Library)] private static partial void EVP_MAC_CTX_free(nint context);
    [LibraryImport(Library)] private static partial int EVP_MAC_init(nint context, byte* key, nuint length, Parameter* parameters);
    [LibraryImport(Library)] private static partial int EVP_MAC_update(nint context, byte* bytes, nuint length);
    [LibraryImport(Library)] private static partial int EVP_MAC_final(nint context, byte* into, out nuint written, nuint length);

    /// <summary>OSSL_PARAM.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Parameter
    {
        public byte* Key;
        public uint Type;
        public void* Data;
        public nuint Length, Returned;
    }

    private static readonly nint s_gcm = Fetch("AES-256-GCM\0"u8, &EVP_CIPHER_fetch), s_ecb = Fetch("AES-256-ECB\0"u8, &EVP_CIPHER_fetch),
        s_sha384 = Fetch("SHA2-384\0"u8, &EVP_MD_fetch), s_hmac = Fetch("HMAC\0"u8, &EVP_MAC_fetch);

    private nint _mac = EVP_MAC_CTX_new(s_hmac);

    public OpenSslCrypto()
    {
        fixed (byte* digest = "digest\0"u8, name = "SHA2-384\0"u8, none = new byte[1])
        {
            Parameter* parameters = stackalloc Parameter[2];
            parameters[0] = new Parameter { Key = digest, Type = Utf8, Data = name, Length = 8 };
            parameters[1] = default;
            Check(EVP_MAC_init(_mac, none, 1, parameters)); // the digest stays, whatever keys come after
        }
    }

    /// <summary>Whether the system has it.</summary>
    public static bool IsThere
    {
        get
        {
            if (!NativeLibrary.TryLoad(Library, out nint library))
                return false;
            NativeLibrary.Free(library);
            return true;
        }
    }

    /// <summary>The version, as the library says it.</summary>
    public static string Version => Marshal.PtrToStringUTF8((nint)OpenSSL_version(0))!;

    private static nint Fetch(ReadOnlySpan<byte> name, delegate*<nint, byte*, byte*, nint> fetch)
    {
        fixed (byte* n = name)
        {
            nint it = fetch(0, n, null);
            return it != 0 ? it : throw new CryptographicException("OpenSSL does not have an algorithm.");
        }
    }

    private static void Check(int result)
    {
        if (result != 1)
            throw new CryptographicException("OpenSSL refuses.");
    }

    public ICipher NewCipher(ReadOnlySpan<byte> key) => new Cipher(key);

    public IBlock NewBlock(ReadOnlySpan<byte> key) => new Block(key);

    public IHash NewHash() => new Hash();

    public void Hmac(ReadOnlySpan<byte> key, ReadOnlySpan<byte> bytes, Span<byte> into)
    {
        fixed (byte* k = key, b = bytes, i = into)
        {
            Check(EVP_MAC_init(_mac, k, (nuint)key.Length, null));
            Check(EVP_MAC_update(_mac, b, (nuint)bytes.Length));
            Check(EVP_MAC_final(_mac, i, out _, (nuint)into.Length));
        }
    }

    /// <summary>It is one HMAC, whose key is the salt (RFC 5869, 2.2).</summary>
    public void Extract(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> salt, Span<byte> into) => Hmac(salt, secret, into);

    /// <summary>Of a hash at most, it is one HMAC, of the information and of a 1 (RFC 5869, 2.3).</summary>
    public void Expand(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> info, Span<byte> into)
    {
        Span<byte> all = stackalloc byte[info.Length + 1], hash = stackalloc byte[IHash.Length];
        info.CopyTo(all);
        all[^1] = 1;
        Hmac(secret, all, hash);
        hash[..into.Length].CopyTo(into);
    }

    public void Dispose() => EVP_MAC_CTX_free(Interlocked.Exchange(ref _mac, 0));

    private sealed class Cipher : ICipher
    {
        private nint _seals = EVP_CIPHER_CTX_new(), _opens = EVP_CIPHER_CTX_new();

        public Cipher(ReadOnlySpan<byte> key)
        {
            fixed (byte* k = key)
            {
                Check(EVP_CipherInit_ex2(_seals, s_gcm, k, null, 1, 0));
                Check(EVP_CipherInit_ex2(_opens, s_gcm, k, null, 0, 0));
            }
        }

        public void Seal(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> text, Span<byte> into, Span<byte> tag, ReadOnlySpan<byte> shown)
        {
            fixed (byte* n = nonce, t = text, i = into, g = tag, s = shown)
            {
                Check(EVP_CipherInit_ex2(_seals, 0, null, n, 1, 0));
                Check(EVP_CipherUpdate(_seals, null, out _, s, shown.Length));
                Check(EVP_CipherUpdate(_seals, i, out _, t, text.Length));
                Check(EVP_CipherFinal_ex(_seals, g, out _)); // which writes nothing
                Check(EVP_CIPHER_CTX_ctrl(_seals, GetTag, tag.Length, g));
            }
        }

        public bool TryOpen(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> text, Span<byte> into, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> shown)
        {
            byte none;
            fixed (byte* n = nonce, t = text, i = into, g = tag, s = shown)
            {
                Check(EVP_CipherInit_ex2(_opens, 0, null, n, 0, 0));
                Check(EVP_CipherUpdate(_opens, null, out _, s, shown.Length));
                Check(EVP_CipherUpdate(_opens, i, out _, t, text.Length));
                Check(EVP_CIPHER_CTX_ctrl(_opens, SetTag, tag.Length, g));
                return EVP_CipherFinal_ex(_opens, &none, out _) == 1;
            }
        }

        public void Dispose()
        {
            EVP_CIPHER_CTX_free(Interlocked.Exchange(ref _seals, 0)); // the server may do it twice, and 0 is nothing to free
            EVP_CIPHER_CTX_free(Interlocked.Exchange(ref _opens, 0));
        }
    }

    private sealed class Block : IBlock
    {
        private nint _context = EVP_CIPHER_CTX_new();

        public Block(ReadOnlySpan<byte> key)
        {
            fixed (byte* k = key)
                Check(EVP_CipherInit_ex2(_context, s_ecb, k, null, 1, 0));
            Check(EVP_CIPHER_CTX_set_padding(_context, 0));
        }

        public void Encrypt(byte[] from, byte[] into)
        {
            fixed (byte* f = from, i = into)
                Check(EVP_CipherUpdate(_context, i, out _, f, IBlock.Length));
        }

        public void Dispose() => EVP_CIPHER_CTX_free(Interlocked.Exchange(ref _context, 0));
    }

    private sealed class Hash : IHash
    {
        private nint _all = EVP_MD_CTX_new(), _now = EVP_MD_CTX_new();

        public Hash() => Check(EVP_DigestInit_ex2(_all, s_sha384, 0));

        public void Add(ReadOnlySpan<byte> bytes)
        {
            fixed (byte* b = bytes)
                Check(EVP_DigestUpdate(_all, b, (nuint)bytes.Length));
        }

        public void Current(Span<byte> into)
        {
            fixed (byte* i = into)
            {
                Check(EVP_MD_CTX_copy_ex(_now, _all));
                Check(EVP_DigestFinal_ex(_now, i, out _));
            }
        }

        public void Dispose()
        {
            EVP_MD_CTX_free(Interlocked.Exchange(ref _all, 0));
            EVP_MD_CTX_free(Interlocked.Exchange(ref _now, 0));
        }
    }
}
