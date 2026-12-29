using System.Security.Cryptography;
using System.Text;
using Evariops.Http.Tests.Tls13;
using Evariops.Http.Tls13;

namespace Evariops.Http.Conformance;

public sealed class StrictTlsHandshakes() : TlsHandshakes(isStrict: true);

/// <summary>The same for browsers, whose key is of X25519 as well.</summary>
public sealed class WebTlsHandshakes() : TlsHandshakes(isStrict: false)
{
    /// <summary>RFC 9846, 7.4.2: keys that make the same secret with any other. The half of ML-KEM is right, and the secret would hold: it is refused all the same.</summary>
    [Theory]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("0100000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("E0EB7A7C3B41B8AE1656E3FAF19FC46ADA098DEB9C32B1FD866205165F49B800")]
    [InlineData("ECFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF7F")]
    public void A_key_of_X25519_that_makes_no_secret_is_refused(string key) => RefusesKey(Convert.FromHexString(key));
}

/// <summary>
/// What RFC 9846 wants of the messages of a client, and RFC 9001 when they come by QUIC: each wrong one ends the handshake with the alert that they name. A
/// client that is right, and not ours, is in the tests of the server.
/// </summary>
public abstract class TlsHandshakes : IDisposable
{
    private const int ServerName = 0, Groups = 10, Schemes = 13, Protocols = 16, Padding = 21, PreSharedKey = 41, Versions = 43, PskModes = 45, Shares = 51, Quic = 57;
    private const int HeaderLength = 4;

    private readonly TestIdentity _identity;
    private readonly bool _isStrict;

    protected TlsHandshakes(bool isStrict)
    {
        TlsProfile profile = isStrict ? TlsProfile.Strict : TlsProfile.Web;
        Assert.SkipUnless(profile.IsSupported, "The cryptography below has not all of the profile.");
        _isStrict = isStrict;
        _identity = new TestIdentity(profile);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _identity?.Dispose();
    }

    // ---- The client --------------------------------------------------------------------------------------------

    private static byte[] Short(int value) => [(byte)(value >> 8), (byte)value];

    private static byte[] Vector(params byte[] bytes) => [.. Short(bytes.Length), .. bytes];

    private static byte[] ShortVector(params byte[] bytes) => [(byte)bytes.Length, .. bytes];

    private static byte[] Message(byte type, params byte[] body) => [type, (byte)(body.Length >> 16), (byte)(body.Length >> 8), (byte)body.Length, .. body];

    private static byte[] Share(int group, byte[] key) => [.. Short(group), .. Vector(key)];

    /// <summary>A hello that is right, for a test to make it wrong in one thing.</summary>
    private sealed class Hello
    {
        /// <summary>The group of the profile, one that it has not, and the bytes of the key that are numbers of ML-KEM.</summary>
        public readonly int Group, OtherGroup, Numbers;
        public int Version = 0x0303;
        public byte[] Session = [], Suites = [0x13, 0x02], Compressions = [0], Behind = [];
        public readonly byte[] Random = RandomNumberGenerator.GetBytes(32);
        public readonly byte[] Key;
        public List<(int Type, byte[] Data)>? Extensions;

        public Hello(bool isStrict)
        {
            (Group, OtherGroup, Numbers) = isStrict ? (0x0202, 0x11EC, 1536) : (0x11EC, 0x0202, 1152);
            using MLKem key = MLKem.GenerateKey(isStrict ? MLKemAlgorithm.MLKem1024 : MLKemAlgorithm.MLKem768);
            Key = isStrict ? key.ExportEncapsulationKey() : [.. key.ExportEncapsulationKey(), 9, .. new byte[31]]; // RFC 7748: the key of a secret that is 1
            Extensions =
            [
                (Versions, ShortVector(3, 4)),
                (Groups, Vector(Short(Group))),
                (Schemes, isStrict ? Vector(9, 4, 9, 5, 9, 6) : Vector(4, 3, 8, 4, 5, 3)),
                (Shares, Vector(Share(Group, Key))),
            ];
        }

        /// <summary>Another extension of a type in the place of the first, or behind the others; without data, none of that type.</summary>
        public Hello With(int type, byte[]? data)
        {
            int at = Extensions!.FindIndex(e => e.Type == type);
            if (data is null)
                Extensions.RemoveAt(at);
            else if (at >= 0)
                Extensions[at] = (type, data);
            else
                Extensions.Add((type, data));
            return this;
        }

        public Hello Also(int type, params byte[] data)
        {
            Extensions!.Add((type, data));
            return this;
        }

        public byte[] ToMessage() =>
            Message(1, [.. Short(Version), .. Random, .. ShortVector(Session), .. Vector(Suites), .. ShortVector(Compressions),
                .. Extensions is null ? [] : Vector([.. Extensions.SelectMany(static e => (byte[])[.. Short(e.Type), .. Vector(e.Data)])]), .. Behind]);
    }

    private sealed class Carrier : IHandshakeCarrier
    {
        public readonly List<(TlsLevel Level, byte[] Messages)> Sent = [];
        public readonly Dictionary<TlsLevel, (byte[] Client, byte[] Server)> Secrets = [];

        public void Send(TlsLevel level, ReadOnlySpan<byte> messages) => Sent.Add((level, messages.ToArray()));

        public void Enter(TlsLevel level, ReadOnlySpan<byte> clientSecret, ReadOnlySpan<byte> serverSecret) => Secrets.Add(level, (clientSecret.ToArray(), serverSecret.ToArray()));

        /// <summary>What a client finishes with that heard all this, computed apart from the server.</summary>
        public byte[] Finish(byte[] hello)
        {
            (byte[] secret, _) = Secrets[TlsLevel.Handshake];
            HashAlgorithmName hash = HashAlgorithmName.SHA384;
            byte[] label = "tls13 finished"u8.ToArray();
            byte[] key = HKDF.Expand(hash, secret, secret.Length, [0, (byte)secret.Length, (byte)label.Length, .. label, 0]);
            return Message(20, CryptographicOperations.HmacData(hash, key, CryptographicOperations.HashData(hash, [.. hello, .. Sent.SelectMany(static s => s.Messages)])));
        }
    }

    private (ServerHandshake Server, Carrier Carrier) Serve(bool overQuic = false, params string[] protocols)
    {
        var carrier = new Carrier();
        return (new ServerHandshake(_identity.Server, [.. protocols.Select(Encoding.ASCII.GetBytes)], carrier, overQuic ? [1, 2, 3] : null), carrier);
    }

    private static TlsAlert Refused(ServerHandshake server, TlsLevel level, params byte[] bytes) => Assert.Throws<TlsException>(() => server.Receive(level, bytes)).Alert;

    // ---- Hellos that are wrong -----------------------------------------------------------------------------------

    private static byte[] WithNumber(byte[] key, int at)
    {
        var wrong = (byte[])key.Clone();
        (wrong[at], wrong[at + 1]) = (0x01, (byte)(wrong[at + 1] & 0xF0 | 0x0D)); // 3329, which is one too many
        return wrong;
    }

    private static readonly Dictionary<string, (TlsAlert Alert, Func<Hello, Hello> Wrong)> s_wrong = new()
    {
        ["3.4: a session longer than its bound"] = (TlsAlert.DecodeError, static h => { h.Session = new byte[33]; return h; }),
        ["3.4: suites of an odd length"] = (TlsAlert.DecodeError, static h => { h.Suites = [0x13, 0x01, 0x13]; return h; }),
        ["3.4: no suite"] = (TlsAlert.DecodeError, static h => { h.Suites = []; return h; }),
        ["4.2.2: a byte behind the extensions"] = (TlsAlert.DecodeError, static h => { h.Behind = [0]; return h; }),
        ["4.2.2: a version of old that is not 1.2"] = (TlsAlert.ProtocolVersion, static h => { h.Version = 0x0304; return h; }),
        ["4.2.2: another version of old"] = (TlsAlert.ProtocolVersion, static h => { h.Version = 0x0301; return h; }),
        ["4.2.2: a compression"] = (TlsAlert.IllegalParameter, static h => { h.Compressions = [1]; return h; }),
        ["4.2.2: a compression beside none"] = (TlsAlert.IllegalParameter, static h => { h.Compressions = [0, 1]; return h; }),
        ["4.2.2: no word on compression"] = (TlsAlert.DecodeError, static h => { h.Compressions = []; return h; }),
        ["4.2.1: no suite in common"] = (TlsAlert.HandshakeFailure, static h => { h.Suites = [0x13, 0x01, 0x13, 0x03, 0xC0, 0x30]; return h; }),
        ["4.3: an extension that comes twice"] = (TlsAlert.IllegalParameter, static h => h.Also(Groups, Vector(Short(h.Group)))),
        ["4.3: an extension that is cut"] = (TlsAlert.DecodeError, static h => h.With(Schemes, [0, 4, 9, 4])),
        ["4.3: an extension with something behind"] = (TlsAlert.DecodeError, static h => h.With(Schemes, [0, 2, 9, 6, 0])),
        ["4.3.1: no extension at all"] = (TlsAlert.ProtocolVersion, static h => { h.Extensions = null; return h; }),
        ["4.3.1: no version"] = (TlsAlert.ProtocolVersion, static h => h.With(Versions, null)),
        ["4.3.1: TLS 1.2 alone"] = (TlsAlert.ProtocolVersion, static h => h.With(Versions, ShortVector(3, 3))),
        ["4.3.1: versions of an odd length"] = (TlsAlert.DecodeError, static h => h.With(Versions, ShortVector(3, 4, 3))),
        ["4.3.1: an empty list of versions"] = (TlsAlert.DecodeError, static h => h.With(Versions, [0])),
        ["4.3.3: no signature in common"] = (TlsAlert.HandshakeFailure, static h => h.With(Schemes, Vector(4, 3, 8, 4, 9, 4, 9, 5, 6, 3))),
        ["4.3.7: no group in common"] = (TlsAlert.HandshakeFailure, static h => h.With(Groups, Vector([0, 0x1D, 0, 0x17, 2, 1, .. Short(h.OtherGroup)]))),
        ["4.3.7: an empty list of groups"] = (TlsAlert.DecodeError, static h => h.With(Groups, Vector())),
        ["4.3.8: two keys of a group"] = (TlsAlert.IllegalParameter, static h => h.With(Shares, Vector([.. Share(h.Group, h.Key), .. Share(h.Group, h.Key)]))),
        ["4.3.8: an empty key"] = (TlsAlert.DecodeError, static h => h.With(Shares, Vector(Share(h.Group, [])))),
        ["4.3.8: a key that is cut"] = (TlsAlert.DecodeError, static h => h.With(Shares, Vector(Share(h.Group, h.Key)[..^1]))),
        ["mlkem, 4.2: a key too short"] = (TlsAlert.IllegalParameter, static h => h.With(Shares, Vector(Share(h.Group, h.Key[..^1])))),
        ["mlkem, 4.2: a key of ML-KEM-768 by itself"] = (TlsAlert.IllegalParameter, static h => h.With(Shares, Vector(Share(h.Group, h.Key[..1184])))),
        ["mlkem, 4.2: a key whose first number is too large"] = (TlsAlert.IllegalParameter, static h => h.With(Shares, Vector(Share(h.Group, WithNumber(h.Key, 0))))),
        ["mlkem, 4.2: a key whose last number but one is"] = (TlsAlert.IllegalParameter, static h => h.With(Shares, Vector(Share(h.Group, WithNumber(h.Key, h.Numbers - 3))))),
        ["4.3.11: something behind the key of before"] = (TlsAlert.IllegalParameter, static h => h.Also(PreSharedKey, 0).Also(Padding)),
        ["4.3.9: a key of before without its modes"] = (TlsAlert.MissingExtension, static h => h.Also(PreSharedKey, 0)),
        ["9.2: no signatures"] = (TlsAlert.MissingExtension, static h => h.With(Schemes, null)),
        ["9.2: no groups"] = (TlsAlert.MissingExtension, static h => h.With(Groups, null)),
        ["9.2: no keys"] = (TlsAlert.MissingExtension, static h => h.With(Shares, null)),
        ["6066, 3: no name in the list"] = (TlsAlert.DecodeError, static h => h.Also(ServerName, Vector())),
        ["6066, 3: two hosts"] = (TlsAlert.IllegalParameter, static h => h.Also(ServerName, Vector([0, .. Vector((byte)'a'), 0, .. Vector((byte)'b')]))),
        ["6066, 3: a host with a NUL"] = (TlsAlert.IllegalParameter, static h => h.Also(ServerName, Vector([0, .. Vector((byte)'a', 0)]))),
        ["7301, 3.2: no protocol in common"] = (TlsAlert.NoApplicationProtocol, static h => h.Also(Protocols, Vector(ShortVector((byte)'x')))),
        ["7301, 3.1: a protocol without a name"] = (TlsAlert.DecodeError, static h => h.Also(Protocols, Vector(0, 2, (byte)'h', (byte)'2'))),
        ["7301, 3.1: no protocol in the list"] = (TlsAlert.DecodeError, static h => h.Also(Protocols, Vector())),
        ["9001, 8.2: words of QUIC over TCP"] = (TlsAlert.UnsupportedExtension, static h => h.Also(Quic, 1)),
    };

    /// <summary>A hello whose key ends with these bytes.</summary>
    protected void RefusesKey(byte[] end)
    {
        var hello = new Hello(_isStrict);
        hello.With(Shares, Vector(Share(hello.Group, [.. hello.Key[..^end.Length], .. end])));
        Assert.Equal(TlsAlert.IllegalParameter, Refused(Serve().Server, TlsLevel.Hello, hello.ToMessage()));
    }

    public static TheoryData<string> Wrong => [.. s_wrong.Keys];

    [Theory]
    [MemberData(nameof(Wrong))]
    public void A_wrong_hello_is_refused(string what)
    {
        (TlsAlert alert, Func<Hello, Hello> wrong) = s_wrong[what];
        (ServerHandshake server, Carrier carrier) = Serve(protocols: "h2");
        Assert.Equal(alert, Refused(server, TlsLevel.Hello, wrong(new Hello(_isStrict)).ToMessage()));
        Assert.Empty(carrier.Sent); // nor does the server say anything before it knows
        server.Dispose();
    }

    [Theory]
    [InlineData("8.1: no protocol", (int)TlsAlert.NoApplicationProtocol)]
    [InlineData("8.2: no word on the transport", (int)TlsAlert.MissingExtension)]
    [InlineData("8.4: a session, to look like TLS 1.2", (int)TlsAlert.IllegalParameter)]
    public void A_wrong_hello_over_QUIC_is_refused(string what, int alert)
    {
        var hello = new Hello(_isStrict);
        if (what[2] != '1')
            hello.Also(Protocols, Vector(ShortVector("h3"u8.ToArray())));
        if (what[2] != '2')
            hello.Also(Quic, 1);
        if (what[2] == '4')
            hello.Session = new byte[32];
        (ServerHandshake server, _) = Serve(overQuic: true, "h3");
        Assert.Equal((TlsAlert)alert, Refused(server, TlsLevel.Hello, hello.ToMessage()));
        server.Dispose();
    }

    /// <summary>Whatever is cut or changed in it, a hello is taken or refused, and nothing else: never does it make the server fail.</summary>
    [Fact]
    public void A_hello_that_is_damaged_is_taken_or_refused()
    {
        byte[] whole = new Hello(_isStrict) { Session = new byte[4] }.Also(ServerName, Vector([0, .. Vector((byte)'a')])).Also(Protocols, Vector(ShortVector("h2"u8.ToArray()))).ToMessage();
        var length = new Hello(_isStrict).Key.Length;
        int key = whole.AsSpan().IndexOf([.. Short(new Hello(_isStrict).Group), .. Short(length)]) + 4;
        int taken = 0, refused = 0;
        void Try(byte[] message)
        {
            (ServerHandshake server, _) = Serve(protocols: "h2");
            try
            {
                server.Receive(TlsLevel.Hello, message);
                taken++;
            }
            catch (TlsException)
            {
                refused++;
            }

            server.Dispose();
        }

        for (int cut = 0; cut < whole.Length - HeaderLength; cut++)
            Try(Message(1, whole[HeaderLength..(HeaderLength + cut)]));
        Assert.Equal(0, taken);
        for (int at = HeaderLength; at < whole.Length; at++)
        {
            if (at == key + 8)
                at = key + length - 8; // the numbers of the key are looked at elsewhere
            foreach (byte value in (byte[])[0, 0xFF, (byte)(whole[at] ^ 1), (byte)(whole[at] ^ 0x80)])
            {
                var changed = (byte[])whole.Clone();
                changed[at] = value;
                Try(changed);
            }
        }

        Assert.InRange(taken, 100, refused);
    }

    // ---- Other messages --------------------------------------------------------------------------------------------

    [Fact]
    public void A_message_out_of_its_place_is_refused()
    {
        byte[] hello = new Hello(_isStrict).ToMessage();
        Assert.Equal(TlsAlert.UnexpectedMessage, Refused(Serve().Server, TlsLevel.Hello, Message(20, new byte[48])));
        Assert.Equal(TlsAlert.UnexpectedMessage, Refused(Serve().Server, TlsLevel.Hello, 2)); // from its first byte on
        Assert.Equal(TlsAlert.UnexpectedMessage, Refused(Serve().Server, TlsLevel.Handshake, hello));
        Assert.Equal(TlsAlert.UnexpectedMessage, Refused(Serve().Server, TlsLevel.Hello, [.. hello, 20])); // 5.1: the keys change between the two
        Assert.Equal(TlsAlert.UnexpectedMessage, Refused(Serve().Server, TlsLevel.Hello, [.. hello, 1])); // even for what may come at that level
        Assert.Equal(TlsAlert.IllegalParameter, Refused(Serve().Server, TlsLevel.Hello, 1, 1, 0, 1)); // longer than any hello is

        (ServerHandshake server, _) = Serve();
        server.Receive(TlsLevel.Hello, hello);
        Assert.Equal(TlsAlert.UnexpectedMessage, Refused(server, TlsLevel.Hello, hello));
        Assert.Equal(TlsAlert.UnexpectedMessage, Refused(server, TlsLevel.Handshake, hello)); // 4.2.2: nothing is agreed on again
    }

    [Fact]
    public void A_client_finishes_with_what_it_heard()
    {
        byte[] hello = new Hello(_isStrict).ToMessage();
        (ServerHandshake server, Carrier carrier) = Serve();
        server.Receive(TlsLevel.Hello, hello);
        Assert.False(server.IsOver);
        byte[] finish = carrier.Finish(hello);
        server.Receive(TlsLevel.Handshake, finish.AsSpan(0, 10));
        Assert.True(server.IsInside);
        server.Receive(TlsLevel.Handshake, finish.AsSpan(10));
        Assert.True(server is { IsOver: true, IsInside: false });
        Assert.Equal(TlsAlert.UnexpectedMessage, Refused(server, TlsLevel.Application, finish));
        Assert.Equal([TlsLevel.Hello, TlsLevel.Handshake], carrier.Sent.Select(static s => s.Level));
        Assert.Equal([TlsLevel.Handshake, TlsLevel.Application], carrier.Secrets.Keys);
        Assert.Equal(4, carrier.Secrets.Values.SelectMany(static s => (byte[][])[s.Client, s.Server]).Select(Convert.ToHexString).Distinct().Count());
    }

    [Theory]
    [InlineData("4.5.3: a proof of something else", (int)TlsAlert.DecryptError)]
    [InlineData("4.5.3: a proof too short", (int)TlsAlert.DecodeError)]
    [InlineData("5.1: something behind it", (int)TlsAlert.UnexpectedMessage)]
    public void A_client_that_finishes_wrongly_is_refused(string what, int alert)
    {
        byte[] hello = new Hello(_isStrict).ToMessage();
        (ServerHandshake server, Carrier carrier) = Serve();
        server.Receive(TlsLevel.Hello, hello);
        byte[] finish = carrier.Finish(hello);
        finish = what.Contains("else", StringComparison.Ordinal) ? [.. finish[..^1], (byte)(finish[^1] ^ 1)] : what.Contains("short", StringComparison.Ordinal) ? Message(20, finish[4..^1]) : [.. finish, 20];
        Assert.Equal((TlsAlert)alert, Refused(server, TlsLevel.Handshake, finish));
    }

    // ---- A second hello ----------------------------------------------------------------------------------------------

    /// <summary>4.2.4: the server asks for a key of its group. The client says the same again, and that key.</summary>
    [Theory]
    [InlineData("right", null)]
    [InlineData("4.2.2: other suites", (int)TlsAlert.IllegalParameter)]
    [InlineData("4.2.2: another session", (int)TlsAlert.IllegalParameter)]
    [InlineData("4.3.8: not the key that was asked", (int)TlsAlert.IllegalParameter)]
    [InlineData("4.3.8: nor its group", (int)TlsAlert.HandshakeFailure)]
    public void A_second_hello_is_the_first_with_the_key_that_was_asked(string what, int? alert)
    {
        var hello = new Hello(_isStrict) { Session = [1, 2, 3] };
        byte[] key = hello.Extensions![^1].Data;
        hello.With(Shares, Vector(Share(0x001D, new byte[32]))).With(Groups, Vector([.. Short(0x001D), .. Short(hello.Group)]));
        (ServerHandshake server, Carrier carrier) = Serve();
        server.Receive(TlsLevel.Hello, hello.ToMessage());

        byte[] asked = Assert.Single(carrier.Sent).Messages;
        byte[] asksAgain = SHA256.HashData("HelloRetryRequest"u8);
        Assert.Equal([3, 3, .. asksAgain, 3, 1, 2, 3, 0x13, 0x02, 0, 0, 12, 0, 43, 0, 2, 3, 4, 0, 51, 0, 2, .. Short(hello.Group)], asked[HeaderLength..]);
        Assert.Empty(carrier.Secrets);
        Assert.Equal(TlsLevel.Hello, server.Level);

        if (what != "4.3.8: not the key that was asked")
            hello.With(Shares, key);
        if (what == "4.2.2: other suites")
            hello.Suites = [0x13, 0x02, 0x13, 0x01];
        if (what == "4.2.2: another session")
            hello.Session = [1, 2, 4];
        if (what == "4.3.8: nor its group")
            hello.With(Groups, Vector(Short(0x001D)));
        if (alert is not null)
        {
            Assert.Equal((TlsAlert)alert, Refused(server, TlsLevel.Hello, hello.ToMessage()));
            return;
        }

        server.Receive(TlsLevel.Hello, hello.ToMessage());
        Assert.Equal([TlsLevel.Hello, TlsLevel.Hello, TlsLevel.Handshake], carrier.Sent.Select(static s => s.Level));
    }

    // ---- What is right -------------------------------------------------------------------------------------------------

    /// <summary>4.3 and 9.3: what is not known is ignored, wherever it is, as clients put some there for that (RFC 8701).</summary>
    [Fact]
    public void What_is_not_known_changes_nothing()
    {
        var hello = new Hello(_isStrict) { Suites = [0x0A, 0x0A, 0x13, 0x02], Session = new byte[32] };
        hello.With(Versions, ShortVector(0x0A, 0x0A, 3, 4, 3, 3)).With(Groups, Vector([0x0A, 0x0A, .. Short(hello.Group)])).With(Schemes, Vector(0x0A, 0x0A, 9, 6, 5, 3))
            .With(Shares, Vector([.. Share(0x0A0A, [0]), .. Share(hello.Group, hello.Key)])).Also(0x0A0A).Also(0x1A1A, 0).Also(0x1A1A, 0).Also(Padding, new byte[200])
            .Also(PskModes, 1, 1).Also(42).Also(49).Also(ServerName, Vector([1, .. Vector(1, 2), 0, .. Vector("example.org"u8.ToArray())])).Also(PreSharedKey, 1, 2, 3);
        (ServerHandshake server, Carrier carrier) = Serve(protocols: "h2");
        server.Receive(TlsLevel.Hello, hello.ToMessage());
        Assert.Equal("example.org", Encoding.ASCII.GetString(server.ServerName));
        Assert.Empty(server.Protocol);
        Assert.Equal([32, .. new byte[32]], carrier.Sent[0].Messages[(HeaderLength + 34)..(HeaderLength + 67)]); // 4.2.3: the session goes back
        server.Receive(TlsLevel.Handshake, carrier.Finish(hello.ToMessage()));
        Assert.True(server.IsOver);
    }

    /// <summary>RFC 9001, 8: over QUIC, each end says how it carries the connection, and they have a protocol.</summary>
    [Fact]
    public void Over_QUIC_the_transport_is_told_both_ways()
    {
        byte[] hello = new Hello(_isStrict).Also(Protocols, Vector(ShortVector("h3"u8.ToArray()))).Also(Quic, 4, 5, 6).ToMessage();
        (ServerHandshake server, Carrier carrier) = Serve(overQuic: true, "h3");
        server.Receive(TlsLevel.Hello, hello);
        Assert.Equal([4, 5, 6], server.ClientQuicParameters);
        Assert.Equal("h3"u8, server.Protocol);
        byte[] flight = carrier.Sent[1].Messages;
        Assert.Equal(Message(8, Vector(0, 16, 0, 5, 0, 3, 2, (byte)'h', (byte)'3', 0, 57, 0, 3, 1, 2, 3)), flight[..22]);
        server.Receive(TlsLevel.Handshake, carrier.Finish(hello));
        Assert.True(server.IsOver);
    }
}
