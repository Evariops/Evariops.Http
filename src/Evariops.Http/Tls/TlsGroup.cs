namespace Evariops.Http.Tls;

/// <summary>A way to exchange keys, as TLS numbers it: what each side sends, and the secret that both have then.</summary>
internal sealed class TlsGroup
{
    /// <summary>ML-KEM alone, at its largest.</summary>
    public static TlsGroup MlKem1024 { get; } = new(TlsKeyExchanges.MLKem1024, "MLKEM1024", 0x0202, clientShare: 1568, serverShare: 1568, secret: 32);

    /// <summary>ML-KEM and X25519: the secret holds as long as one of the two does.</summary>
    public static TlsGroup X25519MlKem768 { get; } = new(TlsKeyExchanges.X25519MLKem768, "X25519MLKEM768", 0x11EC, clientShare: 1184 + 32, serverShare: 1088 + 32, secret: 32 + 32);

    /// <summary>X25519 alone. A quantum computer opens what was recorded of it.</summary>
    public static TlsGroup X25519 { get; } = new(TlsKeyExchanges.X25519, "X25519", 0x001D, clientShare: 32, serverShare: 32, secret: 32);

    private TlsGroup(TlsKeyExchanges its, string name, ushort number, int clientShare, int serverShare, int secret) =>
        (Its, Name, Number, ClientShare, ServerShare, Secret) = (its, name, number, clientShare, serverShare, secret);

    private static readonly TlsGroup[] s_all = [MlKem1024, X25519MlKem768, X25519]; // the best first

    /// <summary>Makes sure that something was named, and nothing that there is not.</summary>
    public static void Check(TlsKeyExchanges keyExchanges)
    {
        const TlsKeyExchanges All = TlsKeyExchanges.PostQuantum | TlsKeyExchanges.X25519;
        if (keyExchanges == 0 || (keyExchanges & ~All) != 0)
            throw new ArgumentOutOfRangeException(nameof(keyExchanges), keyExchanges, "TLS takes a key exchange, or several: TlsKeyExchanges.PostQuantum is those that a quantum computer would not open.");
    }

    /// <summary>Those that it has named, the best first: a client that has it gets that one, and is asked for its key if it did not send it.</summary>
    public static TlsGroup[] Of(TlsKeyExchanges named) => Array.FindAll(s_all, g => (named & g.Its) != 0);

    /// <summary>As an application names it.</summary>
    public TlsKeyExchanges Its { get; }

    /// <summary>As the RFCs do, for the log.</summary>
    public string Name { get; }

    public ushort Number { get; }

    /// <summary>The bytes of the key that a client sends, of what goes back, and of the secret that they make.</summary>
    public int ClientShare { get; }

    public int ServerShare { get; }

    public int Secret { get; }

    /// <summary>The most of these that any has.</summary>
    public const int MostServerShare = 1568, MostSecret = 64;
}
