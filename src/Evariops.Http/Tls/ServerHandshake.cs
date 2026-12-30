using System.Buffers.Binary;
using System.Security.Cryptography;
using Evariops.Http.Buffers;

namespace Evariops.Http.Tls;

/// <summary>
/// The server's side of a handshake of TLS 1.3 (RFC 9846, 2), and of no version before. It takes the messages of the client as they come and gives those of the
/// server and the secrets: how they travel is the carrier's to know, whether by TCP or, as RFC 9001 wants it, by QUIC. The client is not asked for a
/// certificate, and may go on with a session that it was given (<see cref="Sessions"/>), always by a new exchange of keys. The two agree on a profile that both have
/// (<see cref="TlsProfile"/>), and on nothing between two of them: a client without all of one has nothing in common with this.
/// </summary>
/// <param name="offer">Who the server is, by which profiles, and the protocols above that it speaks.</param>
/// <param name="carrier">What carries it.</param>
/// <param name="quicParameters">What the server says of the transport, when that is QUIC, or null.</param>
internal sealed class ServerHandshake(TlsOffer offer, IHandshakeCarrier carrier, byte[]? quicParameters = null) : IDisposable
{
    private const int Header = 4;
    private const int MostHello = 64 * 1024;
    private const int PreSharedKey = 41, SupportedVersions = 43, KeyShare = 51, Protocols = 16, QuicParameters = 57;
    private const int MostSessions = 4; // that are looked at: each costs an attempt to open it

    /// <summary>In the place of a random number, it says that the client is asked for another hello (RFC 9846, 4.2.3).</summary>
    private static ReadOnlySpan<byte> AsksAgain =>
    [
        0xCF, 0x21, 0xAD, 0x74, 0xE5, 0x9A, 0x61, 0x11, 0xBE, 0x1D, 0x8C, 0x02, 0x1E, 0x65, 0xB8, 0x91,
        0xC2, 0xA2, 0x11, 0x16, 0x7A, 0xBB, 0x8C, 0x5E, 0x07, 0x9E, 0x09, 0xE2, 0xC8, 0xA8, 0x33, 0x9C,
    ];

    private ServerIdentity? _identity;  // that of the first hello, whatever its certificate becomes meanwhile
    private TlsGroup? _group;           // of its key exchanges, the one with this client
    private readonly PooledBuffer _in = new(), _out = new();
    private HeldShare _share;           // of a message that has not come whole
    private KeySchedule? _keys;
    private byte[]? _start;             // of the first hello, once the client was asked for another
    private int _resumed = -1;          // which of the sessions of the client goes on, if one does
    private long _since;                // when the server last proved who it is
    private bool _givesSessions;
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
        ReadOnlySpan<byte> came = _in.Written;
        if (came.IsEmpty)
            return;
        if (came[0] != (level == TlsLevel.Hello ? HandshakeType.ClientHello : HandshakeType.Finished))
            throw Unexpected();
        if (came.Length < Header)
            return;
        int length = (came[1] << 16) | (came[2] << 8) | came[3];
        if (level == TlsLevel.Handshake && length != _keys!.Length)
            throw new TlsException(TlsAlert.DecodeError, "The client finishes by what is no hash.");
        if (length > MostHello)
            throw new TlsException(TlsAlert.IllegalParameter, "A message is too long.");
        if (came.Length < Header + length)
        {
            if (!_share.TryHold(came.Length))
                throw new TlsException(TlsAlert.InternalError, "There is no memory left for a message that does not come whole.");
            return;
        }

        if (came.Length > Header + length)
            throw Unexpected(); // each of its messages waits for the server's, and most are the last under their keys (RFC 9846, 5.1)
        if (level == TlsLevel.Hello)
            TakeHello(came);
        else
            TakeFinished(came);
        _in.Release();
        _share.TryHold(0);
    }

    private static TlsException Unexpected() => new(TlsAlert.UnexpectedMessage, "A message is not in its place.");

    // ---- The hellos -----------------------------------------------------------------------------------------

    private void TakeHello(ReadOnlySpan<byte> message)
    {
        var hello = new ClientHello(message[Header..]);
        Check(hello);
        if (_start is not null && !hello.Start.SequenceEqual(_start))
            throw new TlsException(TlsAlert.IllegalParameter, "The second hello is another client's.");
        if (_start is not null && hello.HasEarlyData)
            throw new TlsException(TlsAlert.IllegalParameter, "The client was asked for another hello, and would still go on at once."); // 4.3.10
        if (_start is not null && !hello.ServerName.SequenceEqual(ServerName))
            throw new TlsException(TlsAlert.IllegalParameter, "The second hello is for another host.");
        ServerName = hello.ServerName.ToArray();
        _identity = Choose(hello);
        _group ??= Best(Profile, hello)!;
        KeySchedule keys = _keys ??= new KeySchedule(offer.Cryptography, TlsProfile.Hash);
        HasEarlyData = hello.HasEarlyData;
        WantsDisguise = !hello.SessionId.IsEmpty;
        if (!hello.TryFindShare(_group.Number, out ReadOnlySpan<byte> theirs))
        {
            if (_start is not null)
                throw new TlsException(TlsAlert.IllegalParameter, "The second hello has not the key that was asked.");
            keys.Add(message);
            AskAgain(hello);
            return;
        }

        Resume(hello, message);
        _givesSessions = hello.ResumesWithKeys;
        Protocol = ChooseProtocol(hello);
        ClientQuicParameters = hello.QuicParameters.ToArray();
        Answer(hello, theirs);
    }

    private TlsProfile Profile => _identity!.Profile;

    /// <summary>
    /// Who the server is for this client: by its host, and by the profiles that it has all of (<see cref="TlsOffer.Find"/>). One that has a session may say nothing of signatures, for it may need
    /// none (RFC 9846, 9.2). Who lies between cannot take the strict profile, nor the host, out of a hello unseen: what the server signs, and what both
    /// finish with, is all that was said.
    /// </summary>
    private ServerIdentity Choose(in ClientHello hello)
    {
        if (ClientHello.Has(hello.Suites, TlsProfile.Suite))
        {
            for (int bySession = 0; bySession < (hello.HasPreSharedKey ? 2 : 1); bySession++)
            {
                uint has = 0;
                foreach (TlsProfile profile in offer.Profiles)
                    has |= HasAllOf(profile, hello, bySession > 0) ? profile.Bit : 0;
                if (_identity is null && offer.Find(hello.ServerName, has) is { } one)
                    return one;
                if (_identity is not null && (has & Profile.Bit) != 0)
                    return _identity;
            }
        }

        throw NothingInCommon(hello);
    }

    private static bool HasAllOf(TlsProfile profile, in ClientHello hello, bool bySession) =>
        Best(profile, hello) is not null && (bySession || ClientHello.Has(hello.Schemes, profile.Scheme));

    /// <summary>The best key exchange of a profile that the client has, whether it sent its key or not.</summary>
    private static TlsGroup? Best(TlsProfile profile, in ClientHello hello)
    {
        foreach (TlsGroup group in profile.Groups)
        {
            if (ClientHello.Has(hello.Groups, group.Number))
                return group;
        }

        return null;
    }

    /// <summary>What the client lacks, of what the certificates of this endpoint take. Whoever runs the server is told: this is how old browsers end.</summary>
    private TlsException NothingInCommon(in ClientHello hello)
    {
        bool hasGroup = false, isPostQuantum = true;
        foreach (TlsProfile profile in offer.Profiles)
        {
            hasGroup |= Best(profile, hello) is not null;
            isPostQuantum &= profile != TlsProfile.Compatible;
        }

        return new(TlsAlert.HandshakeFailure, !ClientHello.Has(hello.Suites, TlsProfile.Suite) ? "The client does not have AES-256-GCM."
            : !hasGroup ? isPostQuantum ? "The client has no post-quantum key exchange that the server takes." : "The client has no key exchange that the server takes."
            : "The client does not take a certificate that is signed as the server's.");
    }

    /// <summary>
    /// Adds the hello to what was said, and goes on with the first of the sessions of the client that is one of the server's and still good. When there is none, the server
    /// shows its certificate, that the client has to take.
    /// </summary>
    private void Resume(in ClientHello hello, ReadOnlySpan<byte> message)
    {
        KeySchedule keys = _keys!;
        ReadOnlySpan<byte> proofs = message[^hello.ProofsLength..];
        keys.Add(message[..^hello.ProofsLength]);
        if (hello.ResumesWithKeys)
        {
            Span<byte> secret = stackalloc byte[KeySchedule.MostHash];
            TlsReader sessions = new(hello.Sessions), proofOfEach = new(hello.Proofs);
            for (int i = 0; i < MostSessions && _resumed < 0 && !sessions.IsAtEnd; i++)
            {
                ReadOnlySpan<byte> session = ClientHello.TakeSession(ref sessions), proof = proofOfEach.ShortVector(0);
                if (!_identity!.Sessions.TryOpen(offer.Cryptography, session, secret, out long since))
                    continue;
                if (!keys.Resume(secret, proof))
                    throw new TlsException(TlsAlert.DecryptError, "The client has not the secret of its session."); // and no other is looked at (4.3.11)
                (_resumed, _since) = (i, since);
            }

            CryptographicOperations.ZeroMemory(secret);
        }

        keys.Add(proofs);
        if (_resumed >= 0)
            return;
        if (!hello.HasSchemes)
            throw new TlsException(TlsAlert.MissingExtension, "The client has no session to go on with, and takes no signature.");
        if (!ClientHello.Has(hello.Schemes, Profile.Scheme))
            throw NothingInCommon(hello);
        _since = _identity!.Sessions.Now;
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
        if (!hello.HasGroups || !hello.HasShares || !(hello.HasSchemes || hello.HasPreSharedKey) || (hello.HasPreSharedKey && !hello.HasPskModes) || (quicParameters is not null && !hello.HasQuicParameters))
            throw new TlsException(TlsAlert.MissingExtension, "The hello of the client lacks an extension.");
        if (quicParameters is null && hello.HasQuicParameters)
            throw new TlsException(TlsAlert.UnsupportedExtension, "The client speaks of QUIC, and not over it."); // RFC 9001, 8.2
        if (quicParameters is not null && !hello.SessionId.IsEmpty)
            throw new TlsException(TlsAlert.IllegalParameter, "Over QUIC, there is nobody to look like TLS 1.2 for."); // RFC 9001, 8.4
    }

    private byte[] ChooseProtocol(in ClientHello hello)
    {
        foreach (byte[] ours in offer.Protocols)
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
        WriteHello(hello.SessionId, AsksAgain, [(byte)(_group!.Number >> 8), (byte)_group.Number]);
        carrier.Send(TlsLevel.Hello, _out.Written);
        _out.Release();
    }

    private void Answer(in ClientHello hello, ReadOnlySpan<byte> theirs)
    {
        KeySchedule keys = _keys!;
        TlsGroup group = _group!;
        Span<byte> random = stackalloc byte[32], share = stackalloc byte[4 + TlsGroup.MostServerShare], shared = stackalloc byte[TlsGroup.MostSecret];
        share = share[..(4 + group.ServerShare)];
        shared = shared[..group.Secret];
        Span<byte> client = stackalloc byte[keys.Length], server = stackalloc byte[keys.Length];
        try
        {
            KeyExchange.Answer(offer.Cryptography, group, theirs, share[4..], shared);
            BinaryPrimitives.WriteUInt16BigEndian(share, group.Number);
            BinaryPrimitives.WriteUInt16BigEndian(share[2..], (ushort)group.ServerShare);
            RandomNumberGenerator.Fill(random);
            WriteHello(hello.SessionId, random, share);
            carrier.Send(TlsLevel.Hello, _out.Written);
            _out.Clear();

            keys.EnterHandshake(shared, client, server);
            carrier.Enter(TlsLevel.Handshake, client, server);
            WriteExtensions();
            if (_resumed < 0)
            {
                _out.Write(_identity!.Message);
                keys.Add(_identity!.Message);
                WriteSignature();
            }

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
        WriteShort((_resumed >= 0 ? 6 : 0) + 6 + 4 + share.Length);
        if (_resumed >= 0)
        {
            WriteShort(PreSharedKey);
            WriteShort(2);
            WriteShort(_resumed);
        }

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
        WriteShort(Profile.Scheme);
        Span<byte> room = _out.GetSpan(2 + TlsProfile.MostSignature);
        int length = _identity!.Sign(offer.Cryptography, content, room[2..]);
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
        if (!CryptographicOperations.FixedTimeEquals(message[Header..], _finished.AsSpan(0, _keys!.Length)))
            throw new TlsException(TlsAlert.DecryptError, "The client did not hear what the server said.");
        Level = TlsLevel.Application;
        _keys.Add(message);
        if (_givesSessions)
            GiveSessions();
        _keys.Dispose();
    }

    /// <summary>
    /// Gives the client what it may go on with: two sessions, for it to open two connections, or the one that takes the place of that which it used (RFC 9846, 4.7.1 and
    /// C.4). None says that anything may be sent with it before the handshake: who hears that could say it again.
    /// </summary>
    private void GiveSessions()
    {
        const int Lifetime = 4, Mask = 4, Nonce = 1, Body = Lifetime + Mask + 1 + Nonce + 2 + Sessions.Length + 2;
        Span<byte> secret = stackalloc byte[_keys!.Length];
        _keys.EnterSessions();
        for (byte i = 0; i < (_resumed < 0 ? 2 : 1); i++)
        {
            Span<byte> message = _out.GetSpan(Header + Body)[..(Header + Body)], body = message[Header..], session = body.Slice(Lifetime + Mask + 1 + Nonce + 2, Sessions.Length);
            _keys.MakeSession([i], secret);
            TimeSpan lifetime = _identity!.Sessions.Seal(offer.Cryptography, secret, _since, session);
            BinaryPrimitives.WriteInt32BigEndian(message, (HandshakeType.NewSessionTicket << 24) | Body);
            BinaryPrimitives.WriteUInt32BigEndian(body, (uint)Math.Max(lifetime.TotalSeconds, 0));
            RandomNumberGenerator.Fill(body.Slice(Lifetime, Mask)); // hides the age that the client tells
            body[Lifetime + Mask] = Nonce;
            body[Lifetime + Mask + 1] = i;
            BinaryPrimitives.WriteUInt16BigEndian(body[(Lifetime + Mask + 1 + Nonce)..], Sessions.Length);
            body[^2] = body[^1] = 0; // no extension
            _out.Advance(Header + Body);
        }

        CryptographicOperations.ZeroMemory(secret);
        carrier.Send(TlsLevel.Application, _out.Written);
        _out.Release();
    }

    /// <summary>Forgets its secrets. Those that the carrier was given are the carrier's.</summary>
    public void Dispose()
    {
        _keys?.Dispose();
        CryptographicOperations.ZeroMemory(_finished);
        _in.Release();
        _share.TryHold(0);
        _out.Release();
    }
}
