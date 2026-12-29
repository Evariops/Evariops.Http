using System.Security.Cryptography;

namespace Evariops.Http.Tls13;

/// <summary>How the bytes of a connection are protected, and the hash that its keys come from (RFC 9846, B.4).</summary>
internal enum TlsSuite : ushort
{
    None = 0,
    Aes128GcmSha256 = 0x1301,
    Aes256GcmSha384 = 0x1302,
    ChaCha20Poly1305Sha256 = 0x1303,
}

internal static class TlsSuites
{
    public static HashAlgorithmName HashOf(TlsSuite suite) => suite == TlsSuite.Aes256GcmSha384 ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256;

    /// <summary>
    /// The one that is taken, or none. AES of 128 bits is the fastest where the processor has it, as servers do. A client that puts ChaCha20 before the two
    /// others says that its own does not.
    /// </summary>
    public static TlsSuite Choose(ReadOnlySpan<byte> offered)
    {
        bool has128 = false, has256 = false;
        for (; offered.Length >= 2; offered = offered[2..])
        {
            switch ((TlsSuite)((offered[0] << 8) | offered[1]))
            {
                case TlsSuite.ChaCha20Poly1305Sha256 when !has128 && !has256 && ChaCha20Poly1305.IsSupported:
                    return TlsSuite.ChaCha20Poly1305Sha256;
                case TlsSuite.Aes128GcmSha256:
                    has128 = true;
                    break;
                case TlsSuite.Aes256GcmSha384:
                    has256 = true;
                    break;
            }
        }

        return has128 ? TlsSuite.Aes128GcmSha256 : has256 ? TlsSuite.Aes256GcmSha384 : TlsSuite.None;
    }
}
