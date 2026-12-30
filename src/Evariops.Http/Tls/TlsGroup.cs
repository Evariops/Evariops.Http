namespace Evariops.Http.Tls;

/// <summary>A way to exchange keys, as TLS numbers it: what each side sends, and the secret that both have then.</summary>
internal sealed class TlsGroup
{
    /// <summary>ML-KEM alone, at its largest.</summary>
    public static TlsGroup MlKem1024 { get; } = new(0x0202, clientShare: 1568, serverShare: 1568, secret: 32);

    /// <summary>ML-KEM and X25519: the secret holds as long as one of the two does.</summary>
    public static TlsGroup X25519MlKem768 { get; } = new(0x11EC, clientShare: 1184 + 32, serverShare: 1088 + 32, secret: 32 + 32);

    /// <summary>X25519 alone. A quantum computer opens what was recorded of it.</summary>
    public static TlsGroup X25519 { get; } = new(0x001D, clientShare: 32, serverShare: 32, secret: 32);

    private TlsGroup(ushort number, int clientShare, int serverShare, int secret) => (Number, ClientShare, ServerShare, Secret) = (number, clientShare, serverShare, secret);

    public ushort Number { get; }

    /// <summary>The bytes of the key that a client sends, of what goes back, and of the secret that they make.</summary>
    public int ClientShare { get; }

    public int ServerShare { get; }

    public int Secret { get; }

    /// <summary>The most of these that any has.</summary>
    public const int MostServerShare = 1568, MostSecret = 64;
}
