using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Evariops.Http.Http3;
using Evariops.Http.Quic;
using Evariops.Http.Tests.Http3;
using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;
using static Evariops.Http.Conformance.QuicClient;
using static Evariops.Http.Conformance.TlsWire;

namespace Evariops.Http.Conformance;

/// <summary>
/// What all the rest stands on, and no client would notice: that no nonce comes twice under a key, for who has both texts may read them and make others (RFC 5116, 5.1.1); that what is to be chance is;
/// and that a key makes no more than it is sure for (RFC 9846, 5.5, and RFC 9001, 6.6).
/// </summary>
public sealed class UsesOfKeys(CnsaIdentity cnsa) : IClassFixture<CnsaIdentity>, IDisposable
{
    private readonly List<QuicClient> _clients = [];

    public void Dispose() => _clients.ForEach(static c => c.Dispose());

    private QuicClient Client(TlsCryptography? cryptography = null, long updatesAfter = long.MaxValue, IPath? at = null)
    {
        var client = new QuicClient(cnsa.Identity, null, Parameters(data: 100_000_000, streamData: 100_000_000), at: at, cryptography: cryptography) { UpdatesAfter = updatesAfter };
        _clients.Add(client);
        return client;
    }

    private QuicClient Connect(IPath? at = null)
    {
        QuicClient client = Client(at: at).Connect();
        client.HearAll();
        client.Heard.Clear();
        return client;
    }

    // ---- Once ---------------------------------------------------------------------------------------------------------------

    /// <summary>Whatever the server said, to whom and under how many keys.</summary>
    private static void IsRight(WatchedCryptography watched, int keys, int texts)
    {
        Assert.Empty(watched.Twice);
        Assert.InRange(watched.Sealed, texts, int.MaxValue);
        Assert.InRange(watched.Keys.Length, keys, int.MaxValue);
        Assert.Equal(watched.Keys.Length, watched.Keys.Select(Convert.ToHexString).Distinct().Count()); // nor is a key another connection's
        Assert.All(watched.Keys, static k => Assert.True(k.AsSpan().ContainsAnyExcept((byte)0)));
    }

    /// <summary>Connections that go on with the session of one another, and whose keys change all the time, both ways.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task No_nonce_comes_twice_over_TCP(bool isCnsa)
    {
        const int Connections = 5, Texts = 30;
        TlsSignature kind = isCnsa ? TlsSignature.MLDsa87 : TlsSignature.EcdsaP384;
        Assert.SkipUnless(TlsCryptography.OfSystem.Supports(kind), "The cryptography below has not all of this.");
        using var identity = new TestIdentity(kind);
        var watched = new WatchedCryptography();
        TlsClient.Session[] sessions = [];
        for (int i = 0; i < Connections; i++)
        {
            using var client = new TlsClient(isCnsa);
            client.Hello.Also(PskModes, 1, 1);
            var server = new TlsEcho(identity.Server, mostRecords: 5, cryptography: watched);
            await server.SendAsync(sessions.Length == 0 ? client.SayHello() : client.SayHello(sessions));
            client.Hear(server.TakeAnswer());
            await server.SendAsync(client.Finish());
            for (int j = 0; j < Texts; j++)
            {
                await server.SendAsync([.. client.Seal(23, (byte)j), .. j % 7 == 3 ? client.SayUpdate(asksServer: true) : []]);
                client.Hear(server.TakeAnswer());
            }

            Assert.Equal(Enumerable.Range(0, Texts).Select(static j => (byte)j), client.Heard.Where(static h => h.Type == 23).SelectMany(static h => h.Text));
            Assert.Equal(i == 0 ? -1 : 0, client.Resumed);
            sessions = [client.Sessions[0]];
        }

        IsRight(watched, keys: Connections * (4 + Texts / 5), texts: Connections * Texts);
    }

    /// <summary>A packet that is told again has another number. Some are lost here, and the keys change. QuicPaths has the same looked at over worse networks.</summary>
    [Fact]
    public async Task No_nonce_comes_twice_over_QUIC()
    {
        const int Connections = 3, Bytes = 150_000;
        var watched = new WatchedCryptography();
        for (int i = 0; i < Connections; i++)
        {
            QuicClient client = Client(watched, updatesAfter: 20).Connect();
            client.IsLost = static at => at % 10 == 9;
            client.Say(Stream(0, 0, [1], isLast: true));
            _ = (await client.Link.AcceptAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))!.WriteAsync(new byte[Bytes], true).AsTask();
            for (int j = 0; j < 1000 && !client.IsEnded(0); j++)
            {
                client.Now += 5 * Trip;
                client.AcknowledgeAll();
                if (client.Keys!.HasToForget)
                    client.Keys.Forget();
            }

            Assert.Equal(Bytes, client.Sent(0).Bytes.Length);
        }

        IsRight(watched, keys: Connections * (2 + 2 * 2), texts: Connections * Bytes / 1200);
    }

    // ---- By chance -------------------------------------------------------------------------------------------------------------

    private const int Samples = 64;

    /// <summary>Each byte of them is another most of the time: of 64 that are chance, 57 values or so are.</summary>
    private static void IsChance(string what, IEnumerable<byte[]> samples)
    {
        byte[][] all = [.. samples];
        Assert.Equal(Samples, all.Length);
        for (int at = 0; at < all[0].Length; at++)
            Assert.True(all.Select(s => s[at]).Distinct().Count() > Samples / 2, $"Byte {at} of {what} is no chance.");
    }

    /// <summary>One client says the same each time: all that differs is of the server.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_a_server_makes_is_chance(bool isCnsa)
    {
        TlsSignature kind = isCnsa ? TlsSignature.MLDsa87 : TlsSignature.EcdsaP384;
        Assert.SkipUnless(TlsCryptography.OfSystem.Supports(kind), "The cryptography below has not all of this.");
        using var identity = new TestIdentity(kind);
        using var same = new TlsClient(isCnsa);
        byte[] hello = same.SayHello();
        var hellos = new List<byte[]>();
        for (int i = 0; i < Samples; i++)
        {
            var server = new TlsEcho(identity.Server);
            await server.SendAsync(hello);
            byte[] answer = server.TakeAnswer();
            Assert.Equal((22, 2), (answer[0], answer[5]));
            hellos.Add(answer[5..(5 + BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(3)))]);
        }

        IsChance("the random number of a server", hellos.Select(static h => h[6..38]));
        IsChance("the key of a server", hellos.Select(h => h[^(isCnsa ? 1568 : 1120)..]));
    }

    /// <summary>What seals the sessions of a server is of this one alone, or another would open them, and whoever knows the key would make some.</summary>
    [Fact]
    public void What_seals_a_session_is_chance()
    {
        const int Name = 16;
        var watched = new WatchedCryptography();
        byte[] secret = new byte[KeySchedule.MostHash];
        byte[][] Seal(Sessions sessions, int count) => [.. Enumerable.Range(0, count).Select(_ =>
        {
            var session = new byte[Sessions.Length];
            sessions.Seal(watched, secret, sessions.Now, session);
            return session;
        })];
        using var one = new Sessions(new Still());
        IsChance("the nonce of a session", Seal(one, Samples).Select(static s => s[Name..(Name + TlsCipher.Nonce)]));
        Assert.Single(watched.Keys);

        Sessions[] others = [.. Enumerable.Range(1, Samples - 1).Select(static _ => new Sessions(new Still()))];
        byte[][] sealedByEach = [.. others.Append(one).SelectMany(s => Seal(s, 1))];
        IsChance("the name of a key", sealedByEach.Select(static s => s[..Name]));
        IsChance("the key of the sessions", watched.Keys);
        Assert.All(others, o => Assert.False(o.TryOpen(watched, sealedByEach[^1], new byte[KeySchedule.MostHash], out _)));
        Assert.Empty(watched.Twice);
        Array.ForEach(others, static o => o.Dispose());
    }

    /// <summary>A time that does not go by: nothing is another for that it is later.</summary>
    private sealed class Still : TimeProvider
    {
        public override long GetTimestamp() => 1_000_000;
    }

    /// <summary>What an endpoint gives by its keys is another's nothing, and what it gives for one thing is good for no other.</summary>
    [Fact]
    public void What_an_endpoint_gives_is_its_own()
    {
        byte[] name = [1, 2, 3, 4, 5, 6, 7, 8], client = [2, 0, 0, 80, 127, 0, 0, 1];
        const int Time = sizeof(long), Tag = 16;
        byte[] NameOf(EndpointSecrets of) => BitConverter.GetBytes(of.NameOf(name, client));
        byte[] TokenOf(EndpointSecrets of)
        {
            var token = new byte[EndpointSecrets.TokenLength(name)];
            of.WriteToken(token, name, client, now: 0);
            return token[Time..(Time + Tag)];
        }

        byte[] ResetOf(EndpointSecrets of)
        {
            var token = new byte[OtherPackets.ResetTokenLength];
            of.WriteResetToken(token, name);
            return token;
        }

        EndpointSecrets[] endpoints = [.. Enumerable.Range(0, Samples).Select(static _ => new EndpointSecrets())];
        IsChance("the name of a connection", endpoints.Select(NameOf));
        IsChance("what shows a client", endpoints.Select(TokenOf));
        IsChance("what ends a connection", endpoints.Select(ResetOf));

        // The name goes in clear over the network, and nobody is to learn from it the beginning of what shows a client, nor of what ends its connection
        Assert.Equal(3, new[] { NameOf(endpoints[0]), TokenOf(endpoints[0]), ResetOf(endpoints[0]) }.Select(static b => Convert.ToHexString(b.AsSpan(0, 8))).Distinct().Count());
    }

    // ---- And for no longer than it is sure ---------------------------------------------------------------------------------------

    /// <summary>RFC 9001, 6.6, for AES-GCM: the packets that a key may make, and those that a connection may fail to open.</summary>
    private const long MostSealed = 8_388_608, MostFailed = 4_503_599_627_370_496;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_keys")]
    private static extern ref ApplicationKeys KeysOf(QuicLink link);

    /// <summary>To make so many packets would take a test its whole time: it says that they were.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_sealed")]
    private static extern ref long SealedBy(ApplicationKeys keys);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_failed")]
    private static extern ref long FailedBy(ApplicationKeys keys);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_acknowledged")]
    private static extern ref long HeardBy(ApplicationKeys keys);

    /// <summary>Long before a key is worn, the server takes the next by itself, and nobody misses anything. It is so of the next one too.</summary>
    [Fact]
    public void A_key_is_changed_before_it_is_worn()
    {
        QuicClient client = Connect();
        ApplicationKeys keys = KeysOf(client.Link);
        for (int i = 0; i < 3; i++)
        {
            Assert.InRange(SealedBy(keys), 1, 100); // by this key, and not by the one before
            Assert.False(client.Keys!.HasToForget);
            SealedBy(keys) = MostSealed * 3 / 4;
            client.Say(FrameType.Ping);
            client.Say(FrameType.Ping); // of two packets, it hears at once
            Assert.True(client.Keys.HasToForget); // the client follows
            client.HearAll();
            client.Keys.Forget();
            client.Now += 1_000_000;
            client.Hear();
        }

        client.Say(Stream(0, 0, [1], isLast: true));
        Assert.True(client.Link.AcceptAsync().IsCompletedSuccessfully);
        Assert.Empty(client.Ends);
    }

    /// <summary>A client that does not let the key be changed has its last packet, and nothing more: the connection is over without a word, for there is nothing left to say it by.</summary>
    [Theory]
    [InlineData("an answer")]
    [InlineData("the end")]
    [InlineData("a question to where it may be")]
    public void A_key_that_is_worn_makes_nothing(string what)
    {
        QuicClient client = Connect(new Place("a", 1));
        ApplicationKeys keys = KeysOf(client.Link);
        HeardBy(keys) = PacketNumber.None; // the client never said that it has anything of this key
        SealedBy(keys) = MostSealed - 1;
        client.Send(client.Packet(Application, [FrameType.Ping]));
        client.Say(FrameType.Ping);
        Assert.Equal(FrameType.Ack, Assert.Single(client.Heard).Type);
        client.Heard.Clear();
        if (what == "the end")
        {
            Assert.True(client.Link.CloseAsync(0).IsCompletedSuccessfully);
        }
        else
        {
            if (what != "an answer")
                client.At = new Place("b", 1);
            client.Send(client.Packet(Application, [FrameType.Ping]));
            client.Send(client.Packet(Application, [FrameType.Ping]));
        }

        client.Hear();
        client.Now += 1_000_000;
        client.Say(FrameType.Ping);
        Assert.Empty(client.Heard);
        Assert.Equal(MostSealed, SealedBy(keys));
        Assert.True(client.Link.IsOver);
        client.Now += 60_000_000;
        client.Hear();
        Assert.True(client.Link.IsGone);
    }

    /// <summary>Who sends packets of his own making has so many attempts, and the connection is over: one of them might pass for the client's.</summary>
    [Fact]
    public void So_many_false_packets_and_no_more()
    {
        QuicClient client = Connect();
        FailedBy(KeysOf(client.Link)) = MostFailed - 1;
        byte[] False()
        {
            byte[] packet = client.Packet(Application, [FrameType.Ping]);
            packet[^1] ^= 1;
            return packet;
        }

        client.Send(False());
        client.Say(FrameType.Ping);
        Assert.Empty(client.Ends);
        client.Send(False());
        client.Hear();
        Assert.Equal([(Application, FrameType.Close, (long)QuicError.AeadLimitReached)], client.Ends);
        Assert.Equal(0x0F, (int)QuicError.AeadLimitReached);
        Assert.True(client.Link.IsOver);
    }
}
