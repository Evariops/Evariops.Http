using System.Security.Cryptography;

namespace Evariops.Http.Tls;

/// <summary>What protects the records, the same for all: <c>TLS_AES_256_GCM_SHA384</c>.</summary>
internal static class TlsSuite
{
    public const ushort Number = 0x1302;

    /// <summary>The bytes of its keys.</summary>
    public const int KeyLength = 32;

    public static HashAlgorithmName Hash => HashAlgorithmName.SHA384;
}
