using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;
using static Evariops.Http.Conformance.TlsWire;

namespace Evariops.Http.Conformance;

public sealed class CnsaTlsSessions() : TlsSessions(isCnsa: true);

public sealed class BrowserTlsSessions() : TlsSessions(isCnsa: false);

/// <summary>What RFC 9846 wants of the sessions that a client may go on with (4.3.9, 4.3.11, 4.7.1), and what the server holds to beside: how long they last, and that none is taken by halves.</summary>
public abstract class TlsSessions : IDisposable
{
    private static readonly byte[] s_certified = [8, 11, 15, 20], s_resumed = [8, 20]; // what the server says until it has finished

    /// <summary>A time that a test moves.</summary>
    private sealed class Clock : TimeProvider
    {
        private long _now = 1_000_000;

        public override long GetTimestamp() => _now;

        public override long TimestampFrequency => 1000;

        public void Pass(TimeSpan time) => _now += (long)time.TotalMilliseconds;
    }

    private readonly Clock _clock = new();
    private readonly TlsSignature _kind;
    private readonly TestIdentity _identity;
    private readonly List<TlsClient> _clients = [];

    protected TlsSessions(bool isCnsa)
    {
        _kind = isCnsa ? TlsSignature.MLDsa87 : TlsSignature.EcdsaP384;
        Assert.SkipUnless(TlsCryptography.OfSystem.Supports(_kind), "The cryptography below has not all of this.");
        _identity = new TestIdentity(_kind, clock: _clock);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        foreach (TlsClient client in _clients)
            client.Dispose();
        _identity?.Dispose();
    }

    private TlsClient NewClient(params byte[] modes)
    {
        var client = new TlsClient(_kind == TlsSignature.MLDsa87);
        _clients.Add(client);
        if (modes.Length > 0)
            client.Hello.Also(PskModes, modes);
        return client;
    }

    /// <summary>A client that takes sessions with a new exchange of keys, as all do.</summary>
    private TlsClient NewClient() => NewClient(1, 1);

    /// <summary>The client says its hello, finishes, and gets back what it says.</summary>
    private static async Task AgreeAsync(TlsClient client, TlsCertificate identity, byte[] hello)
    {
        var server = new TlsEcho(identity);
        await server.SendAsync(hello);
        client.Hear(server.TakeAnswer());
        await server.SendAsync([.. client.Finish(), .. client.Seal(23, (byte)'a')]);
        client.Hear(server.TakeAnswer());
        Assert.True(server.IsAgreed);
        Assert.Equal((23, (byte)'a'), (client.Heard[^1].Type, Assert.Single(client.Heard[^1].Text)));
    }

    private async Task<TlsClient> AgreeAsync(params TlsClient.Session[] sessions)
    {
        TlsClient client = NewClient();
        await AgreeAsync(client, _identity.Server, sessions.Length == 0 ? client.SayHello() : client.SayHello(sessions));
        return client;
    }

    private static async Task<TlsAlert> RefusedAsync(TlsCertificate identity, byte[] hello)
    {
        var server = new TlsEcho(identity);
        await server.SendAsync(hello);
        Assert.True(server is { Served.IsCompletedSuccessfully: true, IsAgreed: false });
        byte[] answer = server.TakeAnswer();
        Assert.Equal([21, 3, 3, 0, 2, 2], answer[..^1]); // and nothing before it
        return (TlsAlert)answer[^1];
    }

    // ---- Those that the server gives ------------------------------------------------------------------------------

    /// <summary>4.7.1: two of them, for two connections; and one for the one that was used (C.4).</summary>
    [Fact]
    public async Task A_client_goes_on_with_its_session()
    {
        TlsClient first = await AgreeAsync();
        Assert.Equal(s_certified, first.Flight);
        Assert.Equal(-1, first.Resumed);
        Assert.Equal(2, first.Sessions.Count);

        TlsClient second = await AgreeAsync(first.Sessions[0]);
        Assert.Equal(s_resumed, second.Flight); // neither certificate nor signature
        Assert.Equal(0, second.Resumed);
        TlsClient third = await AgreeAsync(Assert.Single(second.Sessions));
        Assert.Equal(s_resumed, third.Flight);
        Assert.Equal(s_resumed, (await AgreeAsync(first.Sessions[1])).Flight);
    }

    [Fact]
    public async Task Each_session_is_another()
    {
        TlsClient one = await AgreeAsync(), other = await AgreeAsync();
        TlsClient.Session[] all = [.. one.Sessions, .. other.Sessions];
        Assert.All(all, static s => Assert.Equal(7200, s.Lifetime));
        Assert.NotEqual(one.Sessions[0].Nonce, one.Sessions[1].Nonce);
        Assert.Equal(4, all.Select(static s => Convert.ToHexString(s.Mask)).Distinct().Count());
        Assert.Equal(4, all.Select(static s => Convert.ToHexString(s.Secret)).Distinct().Count());
        Assert.Equal(4, all.Select(static s => Convert.ToHexString(s.Bytes)).Distinct().Count());
        Assert.All(all, s => Assert.True(s.Bytes.AsSpan().IndexOf(s.Secret.AsSpan(0, 8)) < 0)); // it is sealed
    }

    /// <summary>4.3.9: without a new exchange of keys, who learns the secret later reads all: the server does not do it, and gives no session for that.</summary>
    [Theory]
    [InlineData(new byte[0], 0)]
    [InlineData(new byte[] { 1, 0 }, 0)]
    [InlineData(new byte[] { 2, 0, 1 }, 2)]
    [InlineData(new byte[] { 1, 7 }, 0)]
    public async Task A_session_is_for_who_exchanges_keys_again(byte[] modes, int expected)
    {
        TlsClient.Session session = (await AgreeAsync()).Sessions[0];
        TlsClient client = NewClient(modes);
        await AgreeAsync(client, _identity.Server, client.SayHello());
        Assert.Equal(expected, client.Sessions.Count);
        if (modes.Length == 0)
            return;
        TlsClient next = NewClient(modes);
        await AgreeAsync(next, _identity.Server, next.SayHello([session]));
        Assert.Equal(expected > 0 ? s_resumed : s_certified, next.Flight);
    }

    /// <summary>They leave with the first response, or at once when nothing was asked yet.</summary>
    [Fact]
    public async Task A_client_that_asks_nothing_yet_has_its_sessions()
    {
        TlsClient client = NewClient();
        var server = new TlsEcho(_identity.Server);
        await server.SendAsync(client.SayHello());
        client.Hear(server.TakeAnswer());
        await server.SendAsync(client.Finish());
        client.Hear(server.TakeAnswer());
        Assert.Equal(2, client.Sessions.Count);
    }

    // ---- Those that a client brings back -----------------------------------------------------------------------------

    /// <summary>4.3.11: a proof that is not right is no reason to try something else.</summary>
    [Theory]
    [InlineData("the proof is changed")]
    [InlineData("the hello is changed")]
    [InlineData("the proof is of another session")]
    [InlineData("the proof is longer")]
    public async Task A_client_that_has_not_the_secret_is_refused(string what)
    {
        List<TlsClient.Session> sessions = (await AgreeAsync()).Sessions;
        TlsClient client = NewClient();
        byte[] hello = what switch
        {
            "the proof is changed" => client.SayHello([sessions[0]], static m => m[^1] ^= 1),
            "the hello is changed" => client.SayHello([sessions[0]], static m => m[10] ^= 1), // its random number
            "the proof is of another session" => client.SayHello([sessions[0] with { Secret = sessions[1].Secret }]),
            _ => Clear(22, client.Hello.Also(PreSharedKey, Offer((sessions[0].Bytes, new byte[64]))).ToMessage()),
        };
        Assert.Equal(TlsAlert.DecryptError, await RefusedAsync(_identity.Server, hello));
    }

    /// <summary>4.3.11: a session that the server does not know, whatever it is, is as none.</summary>
    [Fact]
    public async Task A_session_that_is_damaged_is_none()
    {
        TlsClient.Session session = (await AgreeAsync()).Sessions[0];
        for (int at = 0; at < session.Bytes.Length; at++)
        {
            var damaged = (byte[])session.Bytes.Clone();
            damaged[at] ^= 0x10;
            Assert.Equal(s_certified, (await AgreeAsync(session with { Bytes = damaged })).Flight);
        }

        Assert.Equal(s_certified, (await AgreeAsync(session with { Bytes = session.Bytes[..^1] })).Flight);
        Assert.Equal(s_certified, (await AgreeAsync(session with { Bytes = [.. session.Bytes, 0] })).Flight);
        Assert.Equal(s_certified, (await AgreeAsync(session with { Bytes = [1] })).Flight);
        Assert.Equal(s_resumed, (await AgreeAsync(session)).Flight); // it was right, and still is
    }

    /// <summary>The first that is good goes on; and the server does not try as many as a client cares to send.</summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public async Task A_client_may_offer_several(int before, bool isResumed)
    {
        List<TlsClient.Session> sessions = (await AgreeAsync()).Sessions;
        TlsClient.Session none = sessions[0] with { Bytes = new byte[sessions[0].Bytes.Length] };
        TlsClient client = await AgreeAsync([.. Enumerable.Repeat(none, before), .. sessions]);
        Assert.Equal(isResumed ? before : -1, client.Resumed);
    }

    /// <summary>The certificate vouches for the session: with another one, that of a new server for instance, there is none.</summary>
    [Fact]
    public async Task A_session_is_of_one_certificate()
    {
        TlsClient.Session session = (await AgreeAsync()).Sessions[0];
        using var other = new TestIdentity(_kind, clock: _clock);
        TlsClient client = NewClient();
        await AgreeAsync(client, other.Server, client.SayHello([session]));
        Assert.Equal(s_certified, client.Flight);
    }

    /// <summary>4.2.4: the proof counts what was said before the second hello too.</summary>
    [Fact]
    public async Task A_client_that_is_asked_for_a_key_goes_on_with_its_session()
    {
        TlsClient.Session session = (await AgreeAsync()).Sessions[0];
        TlsClient client = NewClient();
        byte[] shares = client.Hello.Extensions!.Find(static e => e.Type == Shares).Data;
        client.Hello.With(Shares, Vector());
        var server = new TlsEcho(_identity.Server);
        await server.SendAsync(client.SayHello([session]));
        client.Hear(server.TakeAnswer());
        client.Hello.With(Shares, shares);
        await server.SendAsync(client.SayHello([session]));
        client.Hear(server.TakeAnswer());
        await server.SendAsync(client.Finish());
        Assert.True(server.IsAgreed);
        Assert.Equal(s_resumed, client.Flight);
    }

    /// <summary>9.2: a client that has a session may say nothing of signatures. It needs none.</summary>
    [Fact]
    public async Task A_client_with_a_session_takes_no_signature()
    {
        TlsClient.Session session = (await AgreeAsync()).Sessions[0];
        TlsClient client = NewClient();
        client.Hello.With(Schemes, null);
        await AgreeAsync(client, _identity.Server, client.SayHello([session]));
        Assert.Equal(s_resumed, client.Flight);
        TlsClient late = NewClient();
        late.Hello.With(Schemes, null);
        _clock.Pass(TimeSpan.FromHours(3));
        Assert.Equal(TlsAlert.MissingExtension, await RefusedAsync(_identity.Server, late.SayHello([session])));
    }

    /// <summary>4.3.10: what a client would send before the handshake could be said again by who heard it. It is skipped, though the session is the server's own.</summary>
    [Fact]
    public async Task Nothing_is_taken_before_the_handshake()
    {
        TlsClient.Session session = (await AgreeAsync()).Sessions[0];
        TlsClient client = NewClient();
        client.Hello.Also(EarlyData);
        await AgreeAsync(client, _identity.Server, [.. client.SayHello([session]), .. Clear(23, new byte[200])]);
        Assert.Equal(s_resumed, client.Flight);
        Assert.Equal((byte)'a', Assert.Single(client.Heard, static h => h.Type == 23).Text[0]);
    }

    // ---- How long they last ---------------------------------------------------------------------------------------------

    /// <summary>Whenever the key that sealed it was made: it is kept as long as what it sealed.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(60)]
    [InlineData(119)]
    public async Task A_session_lasts_two_hours(int minutes)
    {
        await AgreeAsync(); // the key of the server is made here
        _clock.Pass(TimeSpan.FromMinutes(minutes));
        TlsClient.Session session = (await AgreeAsync()).Sessions[0];
        _clock.Pass(TimeSpan.FromMinutes(119));
        Assert.Equal(s_resumed, (await AgreeAsync(session)).Flight);
        _clock.Pass(TimeSpan.FromMinutes(2));
        Assert.Equal(s_certified, (await AgreeAsync(session)).Flight);
        _clock.Pass(TimeSpan.FromDays(30));
        Assert.Equal(s_certified, (await AgreeAsync(session)).Flight);
    }

    /// <summary>Who takes the key of the server reads the sessions of a few hours, and not of all that it gave: a session begins with the name of its key.</summary>
    [Fact]
    public async Task The_server_takes_another_key_every_two_hours()
    {
        async Task<string> KeyAsync() => Convert.ToHexString((await AgreeAsync()).Sessions[0].Bytes.AsSpan(0, 16));
        string first = await KeyAsync();
        _clock.Pass(TimeSpan.FromMinutes(119));
        Assert.Equal(first, await KeyAsync());
        _clock.Pass(TimeSpan.FromMinutes(2));
        string second = await KeyAsync();
        Assert.NotEqual(first, second);
        _clock.Pass(TimeSpan.FromDays(1));
        Assert.DoesNotContain(await KeyAsync(), (string[])[first, second]);
    }

    /// <summary>4.7.1: one may follow the other for a day. The server has to prove who it is again then: its certificate may have changed, or be no good any more.</summary>
    [Fact]
    public async Task Sessions_do_not_follow_each_other_for_ever()
    {
        TlsClient client = await AgreeAsync();
        for (int hour = 1; hour < 24; hour++)
        {
            _clock.Pass(TimeSpan.FromHours(1));
            client = await AgreeAsync(client.Sessions[0]);
            Assert.Equal(s_resumed, client.Flight);
            Assert.Equal(hour < 23 ? 7200 : 3600, client.Sessions[0].Lifetime);
        }

        _clock.Pass(TimeSpan.FromHours(1));
        client = await AgreeAsync(client.Sessions[0]);
        Assert.Equal(s_certified, client.Flight);
        Assert.Equal(7200, client.Sessions[0].Lifetime);
    }
}
