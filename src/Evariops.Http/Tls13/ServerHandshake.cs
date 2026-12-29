using System.Buffers.Binary;
using System.Security.Cryptography;
using Evariops.Http.Buffers;

namespace Evariops.Http.Tls13;

/// <summary>
/// The server's side of a handshake of TLS 1.3 (RFC 9846, 2), and of no version before. It takes the messages of the client as they come and gives those of the
/// server and the secrets: how they travel is the carrier's to know, whether by TCP or, as RFC 9001 wants it, by QUIC. The client is not asked for a
/// certificate, and there is no session to resume yet: each connection is a full handshake. It has one of each algorithm,
/// those of the profile that the certificate goes with (<see cref="TlsProfile"/>): a client without them has nothing in common with this.
/// </summary>
/// <param name="identity">Who the server is.</param>
/// <param name="protocols">The protocols above that the server speaks, the best first (RFC 7301).</param>
/// <param name="carrier">What carries it.</param>
/// <param name="quicParameters">What the server says of the transport, when that is QUIC, or null.</param>
internal sealed class ServerHandshake(ServerIdentity identity, byte[][] protocols, IHandshakeCarrier carrier, byte[]? quicParameters = null) : IDisposable
{
    private const int Header = 4;
    private const int MostHello = 64 * 1024;
    private const int SupportedVersions = 43, KeyShare = 51, Protocols = 16, QuicParameters = 57;

    /// <summary>In the place of a random number, it says that the client is asked for another hello (RFC 9846, 4.2.3).</summary>
    private static ReadOnlySpan<byte> AsksAgain =>
    [
        0xCF, 0x21, 0xAD, 0x74, 0xE5, 0x9A, 0x61, 0x11, 0xBE, 0x1D, 0x8C, 0x02, 0x1E, 0x65, 0xB8, 0x91,
        0xC2, 0xA2, 0x11, 0x16, 0x7A, 0xBB, 0x8C, 0x5E, 0x07, 0x9E, 0x09, 0xE2, 0xC8, 0xA8, 0x33, 0x9C,
    ];

    private readonly TlsProfile _profile = identity.Profile;
    private readonly PooledBuffer _in = new(), _out = new();
    private KeySchedule? _keys;
    private byte[]? _start;             // of the first hello, once the client was asked for another
    private readonly byte[] _finished = new byte[KeySchedule.MostHash]; // what the client is to finish with

    /// <summary>The level at which the client is to speak next.</summary>
    public TlsLevel Level { get; private set; }

    /// <summary>The client is who began the handshake, and heard what the server said.</summary>
    public bool IsOver => Level == TlsLevel.Application;

    /// <summary>Whether a message has begun and is not whole: nothing else may come in between (RFC 9846, 5.1).</summary>
    public bool IsInside => _in.Length > 0;

    /// <summary>Whether the client has said a whole hello.</summary>
    public bool HasBegun => _keys is not null;

    /// <summary>Whether it goes on at once with what the application says, under keys of before, and has not heard yet that the server does not take that.</summary>
    public bool HasEarlyData { get; private set; }

    /// <summary>Whether it wants the handshake to look like one of TLS 1.2, for what lies between (RFC 9846, E.4).</summary>
    public bool WantsDisguise { get; private set; }

    /// <summary>The protocol above, or nothing: the client names none.</summary>
    public byte[] Protocol { get; private set; } = [];

    /// <summary>The host that the client asks for, or nothing.</summary>
    public byte[] ServerName { get; private set; } = [];

    /// <summary>What the client says of the transport, when that is QUIC. It is true once the handshake is over, and not before.</summary>
    public byte[] ClientQuicParameters { get; private set; } = [];

    /// <summary>Bytes of the client's messages, cut anywhere.</summary>
    /// <exception cref="TlsException">The handshake has failed. The client is to be told why, and nothing more is to be given to this.</exception>
    public void Receive(TlsLevel level, ReadOnlySpan<byte> bytes)
    {
        if (level != Level || IsOver)
            throw Unexpected();
        _in.Write(bytes);
        while (_in.Length > 0)
        {
            ReadOnlySpan<byte> came = _in.Written;
            if (came[0] != (level == TlsLevel.Hello ? HandshakeType.ClientHello : HandshakeType.Finished))
                throw Unexpected();
            if (came.Length < Header)
                return;
            int length = (came[1] << 16) | (came[2] << 8) | came[3];
            if (length > MostHello)
                throw new TlsException(TlsAlert.IllegalParameter, "A message is too long.");
            if (came.Length < Header + length)
                return;
            ReadOnlySpan<byte> message = came[..(Header + length)];
            if (level == TlsLevel.Hello)
                TakeHello(message);
            else
                TakeFinished(message);
            _in.Consume(message.Length);
            if (Level != level && _in.Length > 0)
                throw Unexpected(); // it goes on under keys that it has not begun to use
        }
    }

    private static TlsException Unexpected() => new(TlsAlert.UnexpectedMessage, "A message is not in its place.");

    // ---- The hellos -----------------------------------------------------------------------------------------

    private void TakeHello(ReadOnlySpan<byte> message)
    {
        var hello = new ClientHello(message[Header..]);
        Check(hello);
        if (_start is not null && !hello.Start.SequenceEqual(_start))
            throw new TlsException(TlsAlert.IllegalParameter, "The second hello is another client's.");
        if (!ClientHello.Has(hello.Suites, TlsProfile.Suite) || !ClientHello.Has(hello.Groups, _profile.Group) || !ClientHello.Has(hello.Schemes, _profile.Scheme))
            throw new TlsException(TlsAlert.HandshakeFailure, "The client and the server have nothing in common.");
        KeySchedule keys = _keys ??= new KeySchedule(TlsProfile.Hash);
        keys.Add(message);
        HasEarlyData |= hello.HasEarlyData;
        WantsDisguise = !hello.SessionId.IsEmpty;
        if (!hello.TryFindShare(_profile.Group, out ReadOnlySpan<byte> theirs))
        {
            if (_start is not null)
                throw new TlsException(TlsAlert.IllegalParameter, "The second hello has not the key that was asked.");
            AskAgain(hello);
            return;
        }

        Protocol = ChooseProtocol(hello);
        ServerName = hello.ServerName.ToArray();
        ClientQuicParameters = hello.QuicParameters.ToArray();
        Answer(hello, theirs);
    }

    /// <summary>What a hello has to have (RFC 9846, 9.2), and what it may not.</summary>
    private void Check(in ClientHello hello)
    {
        if (!hello.SpeaksTls13)
            throw new TlsException(TlsAlert.ProtocolVersion, "The client does not speak TLS 1.3.");
        if (hello.OldVersion != 0x0303)
            throw new TlsException(TlsAlert.ProtocolVersion, "Where TLS 1.2 told its version, TLS 1.3 says that it is that.");
        if (hello.Compressions is not [0])
            throw new TlsException(TlsAlert.IllegalParameter, "TLS 1.3 does not compress.");
        if (!hello.HasGroups || !hello.HasShares || !hello.HasSchemes || (hello.HasPreSharedKey && !hello.HasPskModes) || (quicParameters is not null && !hello.HasQuicParameters))
            throw new TlsException(TlsAlert.MissingExtension, "The hello of the client lacks an extension.");
        if (quicParameters is null && hello.HasQuicParameters)
            throw new TlsException(TlsAlert.UnsupportedExtension, "The client speaks of QUIC, and not over it."); // RFC 9001, 8.2
        if (quicParameters is not null && !hello.SessionId.IsEmpty)
            throw new TlsException(TlsAlert.IllegalParameter, "Over QUIC, there is nobody to look like TLS 1.2 for."); // RFC 9001, 8.4
    }

    private byte[] ChooseProtocol(in ClientHello hello)
    {
        foreach (byte[] ours in protocols)
        {
            for (var theirs = new TlsReader(hello.Protocols); !theirs.IsAtEnd;)
            {
                if (theirs.ShortVector(1).SequenceEqual(ours))
                    return ours;
            }
        }

        if (hello.HasProtocols || quicParameters is not null) // over QUIC, there is always one (RFC 9001, 8.1)
            throw new TlsException(TlsAlert.NoApplicationProtocol, "The client speaks none of the protocols of the server.");
        return [];
    }

    // ---- What the server says -------------------------------------------------------------------------------

    /// <summary>It can do the key exchange, and did not send the key: browsers begin with another.</summary>
    private void AskAgain(in ClientHello hello)
    {
        _start = hello.Start.ToArray();
        _keys!.ShortenHello();
        WriteHello(hello.SessionId, AsksAgain, [(byte)(_profile.Group >> 8), (byte)_profile.Group]);
        carrier.Send(TlsLevel.Hello, _out.Written);
        _out.Release();
    }

    private void Answer(in ClientHello hello, ReadOnlySpan<byte> theirs)
    {
        KeySchedule keys = _keys!;
        Span<byte> random = stackalloc byte[32], share = stackalloc byte[4 + TlsProfile.MostServerShare], shared = stackalloc byte[TlsProfile.MostSharedSecret];
        share = share[..(4 + _profile.ServerShare)];
        shared = shared[.._profile.SharedSecret];
        Span<byte> client = stackalloc byte[keys.Length], server = stackalloc byte[keys.Length];
        try
        {
            KeyExchange.Answer(_profile, theirs, share[4..], shared);
            BinaryPrimitives.WriteUInt16BigEndian(share, _profile.Group);
            BinaryPrimitives.WriteUInt16BigEndian(share[2..], (ushort)_profile.ServerShare);
            RandomNumberGenerator.Fill(random);
            WriteHello(hello.SessionId, random, share);
            carrier.Send(TlsLevel.Hello, _out.Written);
            _out.Clear();

            keys.EnterHandshake(shared, client, server);
            carrier.Enter(TlsLevel.Handshake, client, server);
            WriteExtensions();
            _out.Write(identity.Message);
            keys.Add(identity.Message);
            WriteSignature();
            WriteFinished(server);
            keys.Finish(client, _finished);
            carrier.Send(TlsLevel.Handshake, _out.Written);
            Level = TlsLevel.Handshake;

            keys.EnterApplication(client, server);
            carrier.Enter(TlsLevel.Application, client, server);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
            CryptographicOperations.ZeroMemory(client);
            CryptographicOperations.ZeroMemory(server);
            _out.Release();
        }
    }

    /// <summary>Begins a message, whose length is written by <see cref="End"/>. Gives where it is.</summary>
    private int Begin(byte type)
    {
        int at = _out.Length;
        _out.Write([type, 0, 0, 0]);
        return at;
    }

    private void End(int at)
    {
        Span<byte> message = _out.WrittenSpan[at..];
        int length = message.Length - Header;
        message[1] = (byte)(length >> 16);
        message[2] = (byte)(length >> 8);
        message[3] = (byte)length;
        _keys!.Add(message);
    }

    private void WriteShort(int value) => _out.Write([(byte)(value >> 8), (byte)value]);

    /// <summary>A hello, or the demand of another, which has the same form.</summary>
    private void WriteHello(ReadOnlySpan<byte> session, ReadOnlySpan<byte> random, ReadOnlySpan<byte> share)
    {
        int at = Begin(HandshakeType.ServerHello);
        WriteShort(0x0303); // that of TLS 1.2, for what lies between and knows no other
        _out.Write(random);
        _out.Write([(byte)session.Length]);
        _out.Write(session);
        WriteShort(TlsProfile.Suite);
        _out.Write([0]); // it does not compress
        WriteShort(6 + 4 + share.Length);
        WriteShort(SupportedVersions);
        WriteShort(2);
        WriteShort(0x0304);
        WriteShort(KeyShare);
        WriteShort(share.Length);
        _out.Write(share);
        End(at);
    }

    private void WriteExtensions()
    {
        int at = Begin(HandshakeType.EncryptedExtensions);
        WriteShort((Protocol.Length > 0 ? 7 + Protocol.Length : 0) + (quicParameters is not null ? 4 + quicParameters.Length : 0));
        if (Protocol.Length > 0)
        {
            WriteShort(Protocols);
            WriteShort(3 + Protocol.Length);
            WriteShort(1 + Protocol.Length);
            _out.Write([(byte)Protocol.Length]);
            _out.Write(Protocol);
        }

        if (quicParameters is not null)
        {
            WriteShort(QuicParameters);
            WriteShort(quicParameters.Length);
            _out.Write(quicParameters);
        }

        End(at);
    }

    /// <summary>The server signs all that was said: the key of its certificate is its own (RFC 9846, 4.5.2).</summary>
    private void WriteSignature()
    {
        ReadOnlySpan<byte> what = "TLS 1.3, server CertificateVerify\0"u8;
        Span<byte> content = stackalloc byte[64 + what.Length + _keys!.Length];
        content[..64].Fill((byte)' ');
        what.CopyTo(content[64..]);
        _keys.Said(content[(64 + what.Length)..]);

        int at = Begin(HandshakeType.CertificateVerify);
        WriteShort(_profile.Scheme);
        Span<byte> room = _out.GetSpan(2 + TlsProfile.MostSignature);
        int length = identity.Sign(content, room[2..]);
        BinaryPrimitives.WriteUInt16BigEndian(room, (ushort)length);
        _out.Advance(2 + length);
        End(at);
    }

    private void WriteFinished(ReadOnlySpan<byte> secret)
    {
        int length = _keys!.Length;
        Span<byte> proof = stackalloc byte[length];
        _keys.Finish(secret, proof);
        int at = Begin(HandshakeType.Finished);
        _out.Write(proof);
        End(at);
    }

    // ---- The end ----------------------------------------------------------------------------------------------

    private void TakeFinished(ReadOnlySpan<byte> message)
    {
        ReadOnlySpan<byte> expected = _finished.AsSpan(0, _keys!.Length), proof = message[Header..];
        if (proof.Length != expected.Length)
            throw new TlsException(TlsAlert.DecodeError, "The client finishes by what is no hash.");
        if (!CryptographicOperations.FixedTimeEquals(proof, expected))
            throw new TlsException(TlsAlert.DecryptError, "The client did not hear what the server said.");
        Level = TlsLevel.Application;
        _keys.Dispose();
    }

    /// <summary>Forgets its secrets. Those that the carrier was given are the carrier's.</summary>
    public void Dispose()
    {
        _keys?.Dispose();
        CryptographicOperations.ZeroMemory(_finished);
        _in.Release();
        _out.Release();
    }
}
