using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using Evariops.Http.Buffers;
using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;
using static Evariops.Http.Conformance.TlsWire;

namespace Evariops.Http.Conformance;

public sealed class CnsaTlsRecords() : TlsRecords(isCnsa: true);

public sealed class BrowserTlsRecords() : TlsRecords(isCnsa: false);

/// <summary>
/// What RFC 9846 wants of the records of a client over TCP: each wrong one ends the connection with the alert that it names. Nothing is said behind that (6.2), not even
/// in answer to what came right before.
/// </summary>
public abstract class TlsRecords : IDisposable
{
    private const byte ChangeCipherSpec = 20, Alert = 21, Handshake = 22, Text = 23;
    private const byte Warning = 1, Fatal = 2, CloseNotify = 0, UserCanceled = 90;

    private readonly TestIdentity _identity;
    private readonly TlsClient _client;

    protected TlsRecords(bool isCnsa)
    {
        TlsSignature kind = isCnsa ? TlsSignature.MLDsa87 : TlsSignature.EcdsaP384;
        Assert.SkipUnless(TlsCryptography.OfSystem.Supports(kind), "The cryptography below has not all of this.");
        _identity = new TestIdentity(kind);
        _client = new TlsClient(isCnsa);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _client?.Dispose();
        _identity?.Dispose();
    }

    // ---- The client and its server ------------------------------------------------------------------------------

    /// <summary>How far they are when a wrong record comes.</summary>
    private enum Stage
    {
        /// <summary>The client has said nothing.</summary>
        Begins,

        /// <summary>The server has said all that it has to, and waits for the client to finish.</summary>
        Finishes,

        /// <summary>They have agreed.</summary>
        Agrees,
    }

    private async Task SayAsync(TlsEcho server, params byte[] records)
    {
        await server.SendAsync(records);
        _client.Hear(server.TakeAnswer());
    }

    /// <summary>A server that is so far with the client, which has heard nothing yet of what it is to hear next.</summary>
    private async Task<TlsEcho> ServeAsync(Stage stage = Stage.Agrees, long mostRecords = RecordKeys.MostRecords, TlsCryptography? cryptography = null)
    {
        var server = new TlsEcho(_identity.Server, mostRecords: mostRecords, cryptography: cryptography);
        if (stage >= Stage.Finishes)
            await SayAsync(server, _client.SayHello());
        if (stage == Stage.Agrees)
            await SayAsync(server, _client.Finish());
        Assert.Equal(stage == Stage.Agrees, server.IsAgreed);
        _client.Heard.Clear();
        return server;
    }

    private byte[] Say(string text) => _client.Seal(Text, System.Text.Encoding.ASCII.GetBytes(text));

    /// <summary>What the client heard: the text that came back, "+" for a new key of the server's, and the number of an alert.</summary>
    private string Heard => string.Concat(_client.Heard.Select(static h => h.Type switch
    {
        Text => System.Text.Encoding.ASCII.GetString(h.Text),
        Handshake when h.Text is [24, ..] => "+",
        Alert => $"!{(h.Text[0] == (h.Text[1] == CloseNotify ? Warning : Fatal) ? "" : "?")}{h.Text[1]}",
        _ => $"[{h.Type}]",
    }));

    // ---- Records that are wrong -----------------------------------------------------------------------------------

    private static byte[] Changed(byte[] record, Index at)
    {
        record[at] ^= 1;
        return record;
    }

    private static byte[] Times(int count, Func<byte[]> record) => [.. Enumerable.Range(0, count).SelectMany(_ => record())];

    private static readonly Dictionary<string, (Stage Stage, string Heard, Func<TlsClient, byte[]> Records)> s_wrong = new()
    {
        ["5: no TLS"] = (Stage.Begins, "!10", static _ => "GET / HTTP/1.1\r\n\r\n"u8.ToArray()),
        ["5: a type that there is not"] = (Stage.Begins, "!10", static _ => Clear(24, 1)),
        ["5: a change before the hello"] = (Stage.Begins, "!10", static _ => Clear(ChangeCipherSpec, 1)),
        ["5.1: a change inside of the hello"] = (Stage.Begins, "!10", static c => [.. Clear(Handshake, c.Hello.ToMessage()[..50]), .. Clear(ChangeCipherSpec, 1)]),
        ["5.1: an alert inside of the hello"] = (Stage.Begins, "!10", static c => [.. Clear(Handshake, c.Hello.ToMessage()[..50]), .. Clear(Alert, Warning, CloseNotify)]),
        ["5.1: text inside of the hello"] = (Stage.Begins, "!10", static c => [.. Clear(Handshake, c.Hello.ToMessage()[..50]), .. Clear(Text, new byte[50])]),
        ["5.1: text before the hello"] = (Stage.Begins, "!10", static _ => Clear(Text, new byte[50])),
        ["5.1: nothing of a hello"] = (Stage.Begins, "!10", static _ => Clear(Handshake)),
        ["5.1: a record too long in clear, by its header alone"] = (Stage.Begins, "!22", static _ => [Handshake, 3, 1, 0x40, 0x01]),
        ["5.2: a record too long, by its header alone"] = (Stage.Begins, "!22", static _ => [Text, 3, 3, 0x41, 0x01]),
        ["6: an alert that says nothing"] = (Stage.Begins, "!10", static _ => Clear(Alert)),
        ["6: an alert that is cut"] = (Stage.Begins, "!50", static _ => Clear(Alert, Fatal)),
        ["6: two alerts in a record"] = (Stage.Begins, "!50", static _ => Clear(Alert, Warning, UserCanceled, Warning, CloseNotify)),

        ["5: a change that is another"] = (Stage.Finishes, "!10", static _ => Clear(ChangeCipherSpec, 2)),
        ["5: a change that is longer"] = (Stage.Finishes, "!10", static _ => Clear(ChangeCipherSpec, 1, 1)),
        ["5: a change that is protected"] = (Stage.Finishes, "!10", static c => c.Seal(ChangeCipherSpec, 1)),
        ["5: changes without an end"] = (Stage.Finishes, "!10", static _ => Times(33, static () => Clear(ChangeCipherSpec, 1))),
        ["5.1: text before the end of the handshake"] = (Stage.Finishes, "!10", static c => c.Seal(Text, 1)),
        ["5.1: the end of the handshake in clear"] = (Stage.Finishes, "!10", static c => Clear(Handshake, c.FinishMessage)),
        ["5.1: a change inside of the end"] = (Stage.Finishes, "!10", static c => [.. c.Seal(Handshake, c.FinishMessage[..5]), .. Clear(ChangeCipherSpec, 1)]),
        ["5.1: an alert inside of the end"] = (Stage.Finishes, "!10", static c => [.. c.Seal(Handshake, c.FinishMessage[..5]), .. c.Seal(Alert, Warning, CloseNotify)]),
        ["5.2: a record without the keys"] = (Stage.Finishes, "!20", static _ => Clear(Text, new byte[60])),
        ["5.2: a record too short for a proof"] = (Stage.Finishes, "!20", static _ => Clear(Text, new byte[15])),
        ["5.4: a record that does not say what it holds"] = (Stage.Finishes, "!10", static c => c.SealInner(new byte[20])),
        ["5.4: a record of nothing"] = (Stage.Finishes, "!10", static c => c.SealInner([])),
        ["4.5.3: a proof of something else"] = (Stage.Finishes, "!51", static c => c.Seal(Handshake, Changed([.. c.FinishMessage], ^1))),
        ["4.7.3: a new key before the end"] = (Stage.Finishes, "!10", static c => c.SayUpdate(asksServer: false)),

        ["5: a change behind the handshake"] = (Stage.Agrees, "!10", static c => [.. c.Seal(Text, (byte)'a'), .. Clear(ChangeCipherSpec, 1)]),
        ["5.1: a hello behind the handshake"] = (Stage.Agrees, "!10", static c => Clear(Handshake, c.Hello.ToMessage())),
        ["5.1: an alert in clear behind the handshake"] = (Stage.Agrees, "!10", static _ => Clear(Alert, Warning, CloseNotify)),
        ["5.1: nothing of a message"] = (Stage.Agrees, "!10", static c => c.Seal(Handshake)),
        ["5.2: a type that there is not"] = (Stage.Agrees, "!10", static c => c.Seal(24, 1)),
        ["5.2: a text that is changed"] = (Stage.Agrees, "!20", static c => Changed(c.Seal(Text, 1, 2, 3), 5)),
        ["5.2: a proof that is changed"] = (Stage.Agrees, "!20", static c => Changed(c.Seal(Text, 1, 2, 3), ^1)),
        ["5.2: a header that is changed"] = (Stage.Agrees, "!20", static c => Changed(c.Seal(Text, 1, 2, 3), 2)),
        ["5.3: a record that comes twice"] = (Stage.Agrees, "!20", static c => c.Seal(Text, (byte)'a') is var one ? [.. one, .. one] : []),
        ["5.3: a record that is left out"] = (Stage.Agrees, "!20", static c => c.Seal(Text, (byte)'a') is not null ? c.Seal(Text, (byte)'b') : []),
        ["5.4: a text too long by what makes it longer"] = (Stage.Agrees, "!22", static c => c.SealInner([1, Text, .. new byte[16_384]])),
        ["5.1: texts of nothing without an end"] = (Stage.Agrees, "!10", static c => Times(33, () => c.Seal(Text))),
        ["6: an alert that says nothing, protected"] = (Stage.Agrees, "!10", static c => c.Seal(Alert)),
        ["6: an alert that is cut, protected"] = (Stage.Agrees, "!50", static c => c.Seal(Alert, Warning)),
        ["4.7: a hello, protected"] = (Stage.Agrees, "!10", static c => c.Seal(Handshake, c.Hello.ToMessage())),
        ["4.7: another end of the handshake"] = (Stage.Agrees, "!10", static c => c.Seal(Handshake, c.FinishMessage)),
        ["4.7.1: a session, that is the server's to give"] = (Stage.Agrees, "!10", static c => c.Seal(Handshake, Message(4, new byte[20]))),
        ["4.7.2: a certificate that nobody asked for"] = (Stage.Agrees, "!10", static c => c.Seal(Handshake, Message(11, new byte[4]))),
        ["4.7.3: a new key that is neither"] = (Stage.Agrees, "!47", static c => c.Seal(Handshake, Message(24, 2))),
        ["4.7.3: a new key that says nothing"] = (Stage.Agrees, "!50", static c => c.Seal(Handshake, Message(24))),
        ["4.7.3: a new key that says more"] = (Stage.Agrees, "!50", static c => c.Seal(Handshake, Message(24, 0, 0))),
        ["5.1: something behind a new key"] = (Stage.Agrees, "!10", static c => c.Seal(Handshake, [.. Message(24, 0), .. Message(24, 0)])),
        ["5.1: text inside of a new key"] = (Stage.Agrees, "!10", static c => [.. c.Seal(Handshake, 24, 0), .. c.Seal(Text, 1)]),
        ["4.7.3: the old key behind a new one"] = (Stage.Agrees, "!20", static c => [.. c.Seal(Handshake, Message(24, 0)), .. c.Seal(Text, 1)]),
        ["4.7.3: a new key without a word"] = (Stage.Agrees, "!20", static c =>
        {
            byte[] before = c.Seal(Text, (byte)'a');
            c.Update();
            return [.. before, .. c.Seal(Text, 1)];
        }),
        ["4.7.3: new keys without an end"] = (Stage.Agrees, "!10", static c => Times(33, () => c.SayUpdate(asksServer: true))),
    };

    public static TheoryData<string> Wrong => [.. s_wrong.Keys];

    [Theory]
    [MemberData(nameof(Wrong))]
    public async Task A_wrong_record_ends_the_connection(string what)
    {
        (Stage stage, string heard, Func<TlsClient, byte[]> records) = s_wrong[what];
        TlsEcho server = await ServeAsync(stage);
        await SayAsync(server, records(_client));
        Assert.True(server.Served.IsCompletedSuccessfully);
        Assert.Equal(heard, Heard);
        Assert.Equal(stage == Stage.Agrees, server.IsAgreed);
    }

    /// <summary>Whatever byte of its records is changed, and however: what came before is served, and nothing of what is changed nor behind it.</summary>
    [Fact]
    public async Task A_record_that_is_damaged_ends_the_connection()
    {
        byte[] records = [];
        for (int at = 0; at == 0 || at < records.Length; at++)
        {
            foreach (byte change in (byte[])[1, 0x80, 0xFF])
            {
                using var client = new TlsClient(_identity.Server.Signature == TlsSignature.MLDsa87);
                var server = new TlsEcho(_identity.Server);
                await server.SendAsync(client.SayHello());
                client.Hear(server.TakeAnswer());
                await server.SendAsync(client.Finish());
                client.Heard.Clear();
                byte[] first = client.Seal(Text, (byte)'a');
                records = [.. first, .. client.SayUpdate(asksServer: true), .. client.Seal(Text, (byte)'b')];
                records[at] ^= change;
                await server.SendAsync(records);
                await server.LeaveAsync();
                Assert.True(server.Served.IsCompletedSuccessfully);
                client.Hear(server.TakeAnswer());
                string heard = string.Concat(client.Heard.Where(static h => h.Type == Text).Select(static h => (char)h.Text[0]));
                Assert.True(heard == "" || (heard == "a" && at >= first.Length), heard); // served, when the server waits for the rest of a record that says it is longer
                Assert.Equal(Alert, client.Heard[^1].Type);
            }
        }
    }

    // ---- Records that are right -------------------------------------------------------------------------------------

    [Fact]
    public async Task What_makes_a_record_longer_is_not_read()
    {
        TlsEcho server = await ServeAsync();
        await SayAsync(server, _client.SealInner([(byte)'a', Text, .. new byte[1000]]));
        await SayAsync(server, _client.SealInner([Text, .. new byte[1000]])); // nothing, behind nothing
        await SayAsync(server, _client.SealInner([(byte)'b', 0, 0, (byte)'c', Text]));
        await SayAsync(server, _client.SealInner([(byte)'d', Text, .. new byte[16_383]])); // as long as one may be
        Assert.Equal("ab\0\0cd", Heard);
    }

    /// <summary>5.1: the version of a record says nothing, whatever it is.</summary>
    [Fact]
    public async Task The_version_of_a_record_is_ignored()
    {
        byte[] hello = _client.SayHello();
        hello[2] = 1;
        var server = new TlsEcho(_identity.Server);
        await SayAsync(server, hello);
        await SayAsync(server, _client.Finish());
        _client.Heard.Clear();
        await SayAsync(server, _client.SealInner([(byte)'a', Text], version: 0x1234));
        Assert.Equal("a", Heard);
    }

    /// <summary>However the bytes come, and in whatever records.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(1000)]
    public async Task Records_may_be_cut_anywhere(int length)
    {
        var server = new TlsEcho(_identity.Server);
        async Task CutAsync(byte[] records)
        {
            foreach (byte[] piece in records.Chunk(length))
                await server.SendAsync(piece);
            _client.Hear(server.TakeAnswer());
        }

        byte[] hello = _client.SayHello()[5..];
        await CutAsync([.. Clear(Handshake, hello[..1]), .. Clear(Handshake, hello[1..700]), .. Clear(Handshake, hello[700..])]);
        await CutAsync([.. Clear(ChangeCipherSpec, 1), .. _client.Finish(), .. Say("a")]);
        _client.Heard.RemoveAll(static h => h.Type != Text);
        byte[] text = Say("bc"), update = _client.Seal(Handshake, 24, 0, 0), rest = _client.Seal(Handshake, 1, 1);
        _client.Update();
        await CutAsync([.. text, .. update, .. rest, .. Say("d"), .. _client.Seal(Alert, Warning, CloseNotify)]);
        Assert.Equal("abcd!0", Heard.Replace("+", "", StringComparison.Ordinal));
        Assert.Single(Heard, '+'); // before "d", or before all that came with it
    }

    /// <summary>A record of nothing now and then is no flood of them, however many there are.</summary>
    [Fact]
    public async Task Records_of_nothing_may_come_among_others()
    {
        TlsEcho server = await ServeAsync();
        for (int i = 0; i < 5; i++)
            await SayAsync(server, [.. Times(32, () => _client.Seal(Text)), .. Say("a")]);
        Assert.Equal("aaaaa", Heard);
    }

    /// <summary>What is to leave lies in pieces, or in a buffer of the server's own. The client reads one text, in records none of which is too long, and what lay there is as it was.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_lies_in_pieces_is_read_as_one_text(bool byAwsLc)
    {
        TlsEcho server = await ServeAsync(cryptography: byAwsLc ? UnderTest.AwsLc : null);
        PipeWriter output = server.Pipe!.Output;
        var taker = (ITakesPieces)output;
        int[] lengths = [0, 1, 9, 9, 9, 63, 64, 65, 300, 4095, 4096, 16_353, 16_361, 16_362, 16_363, 16_384, 40_000];
        var random = new Random(1);
        byte[] all = new byte[1 << 20];
        random.NextBytes(all);
        for (int i = 0; i < 200; i++)
        {
            List<ReadOnlyMemory<byte>> pieces = [];
            byte[] before = all[..random.GetItems(lengths, 1)[0]];
            if (i % 3 == 0)
                output.Write(before);
            else
                before = [];
            int at = before.Length;
            foreach (int length in random.GetItems(lengths, random.Next(1, 14)))
            {
                pieces.Add(all.AsMemory(at, length));
                at += length;
            }

            byte[] expected = all[..at];
            ValueTask<FlushResult> sending;
            if (i % 4 == 1)
            {
                var ours = new PooledBuffer();
                ours.Write(expected.AsSpan(before.Length));
                sending = taker.SendAsync(ours);
                Assert.True(ours.Written.SequenceEqual(expected.AsSpan(before.Length)));
                ours.Release();
            }
            else
            {
                sending = taker.SendAsync(pieces.ToArray());
            }

            Assert.True(all.AsSpan(0, at).SequenceEqual(expected));
            _client.Heard.Clear();
            _client.Hear(server.TakeAnswer());
            await sending;
            Assert.All(_client.Heard, static h => Assert.True(h.Type == Text && h.Text.Length <= RecordKeys.MostText));
            Assert.True(expected.AsSpan().SequenceEqual((byte[])[.. _client.Heard.SelectMany(static h => h.Text)]), $"{string.Join(' ', pieces.Select(static p => p.Length))} behind {before.Length}");
        }
    }

    // ---- Keys ---------------------------------------------------------------------------------------------------------

    /// <summary>4.7.3: the server says that it goes on with another key before the next text, once for all the times that it was asked to.</summary>
    [Fact]
    public async Task The_server_takes_a_new_key_when_it_is_asked_to()
    {
        TlsEcho server = await ServeAsync();
        await SayAsync(server, [.. Say("a"), .. _client.SayUpdate(asksServer: false), .. Say("b")]);
        Assert.Equal("ab", Heard);
        await SayAsync(server, _client.SayUpdate(asksServer: true));
        await SayAsync(server, _client.SayUpdate(asksServer: true));
        await SayAsync(server, _client.SayUpdate(asksServer: false));
        Assert.Equal("ab", Heard);
        await SayAsync(server, Say("c"));
        await SayAsync(server, Say("d"));
        Assert.Equal("ab+cd", Heard);
    }

    /// <summary>5.5: and by itself, before a key has made more records than it is sure for.</summary>
    [Fact]
    public async Task The_server_takes_a_new_key_before_one_is_worn()
    {
        TlsEcho server = await ServeAsync(mostRecords: 2);
        foreach (string text in (string[])["a", "b", "c", "d", "e"])
            await SayAsync(server, Say(text));
        Assert.Equal("ab+cd+e", Heard);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_ours")]
    private static extern ref RecordKeys KeysOf(TlsPipe pipe);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Count>k__BackingField")]
    private static extern ref long CountOf(RecordKeys keys);

    /// <summary>5.5: 2^24.5 records as long as can be, by AES-GCM, and the last of them is what says that another key comes.</summary>
    [Fact]
    public async Task A_key_makes_no_more_than_it_is_sure_for()
    {
        const int Most = 23_726_566;
        TlsEcho server = await ServeAsync();
        await SayAsync(server, Say("a"));
        CountOf(KeysOf(server.Pipe!)) = Most - 1;
        _client.Skip(Most - 1);
        await SayAsync(server, Say("b"));
        await SayAsync(server, Say("c"));
        Assert.Equal("a+bc", Heard);
    }

    // ---- The handshake ------------------------------------------------------------------------------------------------

    /// <summary>E.4: the server changes nothing, and says so, for a client that wants to look like one of before. It does once, behind its first message.</summary>
    [Theory]
    [InlineData(false, false, "[22][23]")]
    [InlineData(true, false, "[22][20][23]")]
    [InlineData(true, true, "[22][20][22][23]")]
    public async Task The_server_looks_like_one_of_before_for_who_wants_it(bool wants, bool isAskedAgain, string expected)
    {
        var server = new TlsEcho(_identity.Server);
        Hello hello = _client.Hello;
        hello.Session = wants ? new byte[32] : [];
        var types = new List<byte>();
        async Task SayHelloAsync()
        {
            await server.SendAsync(_client.SayHello());
            byte[] answer = server.TakeAnswer();
            for (int at = 0; at < answer.Length; at += 5 + ((answer[at + 3] << 8) | answer[at + 4]))
                types.Add(answer[at]);
            _client.Hear(answer);
        }

        if (isAskedAgain)
        {
            byte[] shares = hello.Extensions![^1].Data;
            hello.With(Shares, Vector());
            await SayHelloAsync();
            hello.With(Shares, shares);
        }

        await SayHelloAsync();
        await SayAsync(server, [.. Clear(ChangeCipherSpec, 1), .. _client.Finish()]);
        Assert.True(server.IsAgreed);
        Assert.Equal(expected, string.Concat(types.Select(static t => $"[{t}]")));
    }

    /// <summary>
    /// 4.3.10: a client with a session of another server's goes on at once, under keys that this one has not. That is skipped, up to a bound, and the handshake is
    /// that of any other.
    /// </summary>
    [Theory]
    [InlineData(false, 3, 1000, true)]
    [InlineData(true, 3, 1000, true)]
    [InlineData(false, 4, 16_000, true)]
    [InlineData(false, 6, 16_000, false)]
    [InlineData(true, 6, 16_000, false)]
    [InlineData(false, 65, 20, false)] // each costs an attempt, however short it is
    [InlineData(false, 0, 0, true)]
    public async Task What_a_client_sends_too_early_is_skipped(bool isAskedAgain, int records, int length, bool isAgreed)
    {
        var server = new TlsEcho(_identity.Server);
        Hello hello = _client.Hello;
        byte[] shares = hello.Extensions![^1].Data;
        hello.Also(EarlyData).Also(PskModes, 1, 1);
        if (isAskedAgain)
            hello.With(Shares, Vector());
        hello.Also(PreSharedKey, OfferNone);
        await SayAsync(server, [.. _client.SayHello(), .. Clear(ChangeCipherSpec, 1), .. Times(records, () => Clear(Text, new byte[length]))]);
        if (isAgreed && isAskedAgain)
        {
            hello.With(Shares, shares).With(EarlyData, null);
            await SayAsync(server, _client.SayHello());
        }

        if (isAgreed)
            await SayAsync(server, [.. _client.Finish(), .. Say("a")]);
        Assert.Equal((isAgreed, !isAgreed), (server.IsAgreed, server.Served.IsCompletedSuccessfully));
        Assert.EndsWith(isAgreed ? "a" : isAskedAgain ? "!10" : "!20", Heard);
        if (!isAgreed)
            return;
        await SayAsync(server, Clear(Text, new byte[50])); // what does not open is no longer skipped
        Assert.EndsWith("a!20", Heard);
    }

    /// <summary>4.3.10: a record that opens is the first behind those that came too early, and none is skipped from there on.</summary>
    [Fact]
    public async Task Nothing_is_skipped_behind_a_record_that_opens()
    {
        var server = new TlsEcho(_identity.Server);
        _client.Hello.Also(EarlyData).Also(PskModes, 1, 1).Also(PreSharedKey, OfferNone);
        await SayAsync(server, _client.SayHello());
        await SayAsync(server, [.. Clear(Text, new byte[50]), .. _client.Seal(Alert, Warning, UserCanceled)]);
        Assert.False(server.Served.IsCompleted);
        await SayAsync(server, Clear(Text, new byte[50]));
        Assert.True(server.Served.IsCompletedSuccessfully);
        Assert.EndsWith("!20", Heard);
    }

    /// <summary>4.3.10: nor behind a second hello, that comes once all that was sent too early has.</summary>
    [Fact]
    public async Task Nothing_is_skipped_behind_a_second_hello()
    {
        var server = new TlsEcho(_identity.Server);
        Hello hello = _client.Hello;
        byte[] shares = hello.Extensions![^1].Data;
        hello.Also(EarlyData).Also(PskModes, 1, 1).With(Shares, Vector()).Also(PreSharedKey, OfferNone);
        await SayAsync(server, [.. _client.SayHello(), .. Clear(Text, new byte[50])]);
        hello.With(Shares, shares).With(EarlyData, null);
        await SayAsync(server, _client.SayHello());
        Assert.False(server.Served.IsCompleted);
        await SayAsync(server, Clear(Text, new byte[50]));
        Assert.True(server.Served.IsCompletedSuccessfully);
        Assert.EndsWith("!20", Heard);
    }

    // ---- The end --------------------------------------------------------------------------------------------------------

    /// <summary>6.1: what comes behind the last word of the client is not read, and the server says its own.</summary>
    [Fact]
    public async Task The_end_of_a_client_is_answered()
    {
        TlsEcho server = await ServeAsync();
        await SayAsync(server, [.. Say("a"), .. _client.Seal(Alert, Warning, UserCanceled), .. _client.Seal(Alert, Warning, CloseNotify), .. Say("b"), 1, 2, 3, 4, 5, 6]);
        Assert.Equal("a!0", Heard);
        Assert.True(server.Served.IsCompletedSuccessfully);
    }

    /// <summary>A client that leaves without a word is told that nothing more comes, if it can still hear it.</summary>
    [Fact]
    public async Task A_client_may_leave_without_a_word()
    {
        TlsEcho server = await ServeAsync();
        await SayAsync(server, [.. Say("a"), .. Say("b")[..10]]);
        await server.LeaveAsync();
        _client.Hear(server.TakeAnswer());
        Assert.Equal("a!0", Heard);
        Assert.True(server.Served.IsCompletedSuccessfully);
    }

    /// <summary>6.2: an error of the client's ends the connection, known or not, whatever it says of how bad it is. Nothing is said behind it, not even that.</summary>
    [Theory]
    [InlineData(Fatal, 51)]
    [InlineData(Warning, 80)]
    [InlineData(Warning, 200)]
    public async Task An_error_of_the_client_ends_the_connection(byte level, byte error)
    {
        TlsEcho server = await ServeAsync();
        await SayAsync(server, [.. Say("a"), .. _client.Seal(Alert, level, error), .. Say("b")]);
        Assert.True(server.Served.IsCompletedSuccessfully);
        Assert.Equal("", Heard);
    }

    /// <summary>A client that does not take the hello of the server has no keys to say it with.</summary>
    [Theory]
    [InlineData(Fatal, 47)]
    [InlineData(Warning, CloseNotify)]
    public async Task A_client_may_give_up_the_handshake_in_clear(byte level, byte alert)
    {
        TlsEcho server = await ServeAsync(Stage.Finishes);
        await SayAsync(server, Clear(Alert, level, alert));
        Assert.True(server is { Served.IsCompletedSuccessfully: true, IsAgreed: false });
        Assert.Equal("", Heard);
    }
}
