namespace Evariops.Http.Tls;

/// <summary>The messages of a handshake (RFC 9846, B.3).</summary>
internal static class HandshakeType
{
    public const byte ClientHello = 1, ServerHello = 2, NewSessionTicket = 4, EncryptedExtensions = 8, Certificate = 11, CertificateVerify = 15, Finished = 20, KeyUpdate = 24;
}

/// <summary>What a client begins with (RFC 9846, 4.2.2), as it lies in its message. Extensions that are not known are ignored.</summary>
internal readonly ref struct ClientHello
{
    private const int ServerNameType = 0, GroupsType = 10, SchemesType = 13, ProtocolsType = 16, PreSharedKeyType = 41, EarlyDataType = 42, VersionsType = 43, PskModesType = 45, SharesType = 51, QuicType = 57;

    private const int Types = 1 << 16;

    private readonly ulong _seen; // the extensions of a type below 64: the known ones are

    /// <summary>What it says of its version where those of before TLS 1.3 did.</summary>
    public readonly int OldVersion;

    /// <summary>All that comes before the extensions, which a second hello does not change.</summary>
    public readonly ReadOnlySpan<byte> Start;

    public readonly ReadOnlySpan<byte> SessionId, Suites, Compressions;

    /// <summary>Numbers of two bytes each.</summary>
    public readonly ReadOnlySpan<byte> Groups, Schemes;

    /// <summary>Its keys, for some of its groups: see <see cref="TryFindShare"/>.</summary>
    public readonly ReadOnlySpan<byte> Shares;

    /// <summary>The protocols above, each behind its length of one byte.</summary>
    public readonly ReadOnlySpan<byte> Protocols;

    public readonly ReadOnlySpan<byte> ServerName, QuicParameters;

    /// <summary>The sessions that it would go on with, each with its age, and the proofs that it has their secrets, as many (RFC 9846, 4.3.11).</summary>
    public readonly ReadOnlySpan<byte> Sessions, Proofs;

    /// <summary>The bytes of the proofs and of their length: the last of the message, which they are the proof of but for these.</summary>
    public readonly int ProofsLength;

    /// <summary>Whether it would go on with a session, or be given one to go on with, by a new exchange of keys. The other way tells all to who learns the secret later.</summary>
    public readonly bool ResumesWithKeys;

    /// <summary>Whether it speaks TLS 1.3. Nothing else counts when it does not.</summary>
    public readonly bool SpeaksTls13;

    public bool HasGroups => Has(GroupsType);
    public bool HasSchemes => Has(SchemesType);
    public bool HasShares => Has(SharesType);
    public bool HasProtocols => Has(ProtocolsType);
    public bool HasQuicParameters => Has(QuicType);
    public bool HasPreSharedKey => Has(PreSharedKeyType);
    public bool HasPskModes => Has(PskModesType);
    public bool HasEarlyData => Has(EarlyDataType);

    private bool Has(int type) => (_seen & (1UL << type)) != 0;

    /// <param name="body">The message, without its type and length.</param>
    public ClientHello(ReadOnlySpan<byte> body)
    {
        const int Random = 32, MostSessionId = 32;
        var reader = new TlsReader(body);
        OldVersion = reader.Short();
        reader.Take(Random);
        SessionId = reader.ShortVector(0);
        if (SessionId.Length > MostSessionId)
            throw new TlsException(TlsAlert.DecodeError, "The session of the client is too long.");
        Suites = reader.Vector(2, item: 2);
        Compressions = reader.ShortVector(1);
        Start = body[..^reader.Left];
        if (reader.IsAtEnd)
            return; // no extensions: it is from before TLS 1.3
        var extensions = new TlsReader(reader.Vector(0));
        reader.End();
        Span<ulong> came = stackalloc ulong[Types / 64]; // a bit for each type, known or not: a hello has room for thousands of them
        while (!extensions.IsAtEnd)
        {
            int type = extensions.Short();
            var data = new TlsReader(extensions.Vector(0));
            if (HasPreSharedKey)
                throw new TlsException(TlsAlert.IllegalParameter, "An extension comes behind the one that is to be the last.");
            ulong bit = 1UL << (type & 63);
            if ((came[type / 64] & bit) != 0)
                throw new TlsException(TlsAlert.IllegalParameter, "An extension comes twice.");
            came[type / 64] |= bit;
            if (type >= 64)
                continue;
            _seen |= bit;
            switch (type)
            {
                case ServerNameType:
                    ServerName = NameOf(data);
                    break;
                case GroupsType:
                    Groups = data.Vector(2, item: 2);
                    data.End();
                    break;
                case SchemesType:
                    Schemes = data.Vector(2, item: 2);
                    data.End();
                    break;
                case ProtocolsType:
                    Protocols = data.Vector(2);
                    data.End();
                    for (var protocols = new TlsReader(Protocols); !protocols.IsAtEnd;)
                        protocols.ShortVector(1);
                    break;
                case VersionsType:
                    ReadOnlySpan<byte> versions = data.ShortVector(2, item: 2);
                    data.End();
                    for (; !versions.IsEmpty; versions = versions[2..])
                        SpeaksTls13 |= versions[0] == 3 && versions[1] == 4;
                    break;
                case PskModesType:
                    const byte WithKeys = 1;
                    ResumesWithKeys = data.ShortVector(1).Contains(WithKeys);
                    data.End();
                    break;
                case PreSharedKeyType:
                    Sessions = data.Vector(7);
                    ProofsLength = data.Left;
                    Proofs = data.Vector(33);
                    data.End();
                    if (Count(Sessions, areProofs: false) != Count(Proofs, areProofs: true))
                        throw new TlsException(TlsAlert.IllegalParameter, "The client has not a proof for each of its sessions.");
                    break;
                case SharesType:
                    Shares = data.Vector(0);
                    data.End();
                    for (var shares = new TlsReader(Shares); !shares.IsAtEnd;)
                    {
                        shares.Short();
                        shares.Vector(1);
                    }

                    break;
                case QuicType:
                    QuicParameters = data.Take(data.Left);
                    break;
            }
        }
    }

    private static int Count(ReadOnlySpan<byte> list, bool areProofs)
    {
        const int LeastProof = 32;
        int count = 0;
        for (var reader = new TlsReader(list); !reader.IsAtEnd; count++)
        {
            if (areProofs)
                reader.ShortVector(LeastProof);
            else
                TakeSession(ref reader);
        }

        return count;
    }

    /// <summary>The next of <see cref="Sessions"/>. How old the client says that it is counts for what it sends too early, which the server does not take.</summary>
    public static ReadOnlySpan<byte> TakeSession(ref TlsReader sessions)
    {
        const int Age = 4;
        ReadOnlySpan<byte> session = sessions.Vector(1);
        sessions.Take(Age);
        return session;
    }

    /// <summary>The host that it asks for (RFC 6066, 3).</summary>
    private static ReadOnlySpan<byte> NameOf(TlsReader data)
    {
        const int Host = 0;
        var names = new TlsReader(data.Vector(1));
        data.End();
        ReadOnlySpan<byte> host = default;
        while (!names.IsAtEnd)
        {
            int type = names.Byte();
            ReadOnlySpan<byte> name = names.Vector(1);
            if (type != Host)
                continue;
            if (!host.IsEmpty || name.Contains((byte)0))
                throw new TlsException(TlsAlert.IllegalParameter, "The client asks for no host, or for two.");
            host = name;
        }

        return host;
    }

    /// <summary>Whether a number is one of these.</summary>
    public static bool Has(ReadOnlySpan<byte> numbers, ushort number)
    {
        for (; !numbers.IsEmpty; numbers = numbers[2..])
        {
            if (((numbers[0] << 8) | numbers[1]) == number)
                return true;
        }

        return false;
    }

    /// <summary>Its key of a group. One that comes twice is an error.</summary>
    public bool TryFindShare(ushort group, out ReadOnlySpan<byte> key)
    {
        key = default;
        for (var shares = new TlsReader(Shares); !shares.IsAtEnd;)
        {
            int of = shares.Short();
            ReadOnlySpan<byte> one = shares.Vector(1);
            if (of != group)
                continue;
            if (!key.IsEmpty)
                throw new TlsException(TlsAlert.IllegalParameter, "The client has two keys of a group.");
            key = one;
        }

        return !key.IsEmpty;
    }
}
