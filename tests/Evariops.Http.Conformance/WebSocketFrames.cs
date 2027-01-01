using System.Buffers.Binary;
using System.Text;
using Evariops.Http.Tests.Http2;
using Evariops.Http.Tests.Http3;
using Evariops.Http.WebSockets;

namespace Evariops.Http.Conformance;

public sealed class WebSocketFramesOverHttp1() : WebSocketFrames(overHttp: 1);

/// <summary>The same in a stream of HTTP/2 (RFC 8441).</summary>
public sealed class WebSocketFramesOverHttp2() : WebSocketFrames(overHttp: 2);

/// <summary>The same in a stream of HTTP/3 (RFC 9220).</summary>
public sealed class WebSocketFramesOverHttp3() : WebSocketFrames(overHttp: 3);

/// <summary>WebSockets as RFC 6455 wants them: the handshake, the frames, their cuts, their text, and their end.</summary>
public abstract class WebSocketFrames(int overHttp)
{
    private const int Continuation = 0, Text = 1, Binary = 2, Close = 8, Ping = 9, Pong = 10;

    private static readonly Router s_router = new Router().Map(Verb.Get, "/ws", static async exchange =>
    {
        using WebSocketLink socket = exchange.AcceptWebSocket(new() { DangerousEnableCompression = true });
        do
        {
            while (socket.TryRead(out MessageKind kind, out ReadOnlySpan<byte> message))
                socket.Write(kind, message);
        }
        while (await socket.WaitAsync());
    }).Map(Verb.Get, "/page", static exchange =>
    {
        exchange.Response.Send("text/plain"u8, "a page"u8);
        return default;
    });

    private static string Upgrade(string without = "", string with = "") =>
        string.Concat(new[]
        {
            "GET /ws HTTP/1.1\r\n", "Host: a\r\n", "Upgrade: websocket\r\n", "Connection: keep-alive, Upgrade\r\n", "Sec-WebSocket-Version: 13\r\n", "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n",
        }.Where(l => without.Length == 0 || !l.StartsWith(without, StringComparison.Ordinal))) + with + "\r\n";

    private static byte[] Frame(int code, byte[] payload, bool isLast = true, bool isMasked = true, int reserved = 0)
    {
        byte[] mask = [0x37, 0xFA, 0x21, 0x3D];
        byte first = (byte)((isLast ? 0x80 : 0) | reserved | code), masked = (byte)(isMasked ? 0x80 : 0);
        var length = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(length, payload.Length);
        byte[] header = payload.Length < 126 ? [first, (byte)(masked | payload.Length)]
            : payload.Length <= ushort.MaxValue ? [first, (byte)(masked | 126), .. length[6..]]
            : [first, (byte)(masked | 127), .. length];
        return isMasked ? [.. header, .. mask, .. payload.Select((b, i) => (byte)(b ^ mask[i % 4]))] : [.. header, .. payload];
    }

    private static byte[] Frame(int code, string text, bool isLast = true) => Frame(code, Encoding.UTF8.GetBytes(text), isLast);

    private static List<(int Code, byte[] Payload)> Read(byte[] bytes)
    {
        var frames = new List<(int, byte[])>();
        for (int at = 0; at < bytes.Length;)
        {
            Assert.Equal(0x80, bytes[at] & 0xB0); // whole, and nothing reserved but what says that it is compressed
            Assert.Equal(0, bytes[at + 1] & 0x80); // 5.1: a server masks nothing
            int length = bytes[at + 1], header = 2;
            if (length == 126)
                (length, header) = (BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at + 2)), 4);
            else if (length == 127)
                (length, header) = ((int)BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(at + 2)), 10);
            frames.Add((bytes[at] & 0x4F, bytes[(at + header)..(at + header + length)]));
            at += header + length;
        }

        return frames;
    }

    private Task<(bool IsOver, List<(int Code, byte[] Payload)> Frames)> SendAsync(params byte[][] frames) => SendAsync("", frames);

    private async Task<(bool IsOver, List<(int Code, byte[] Payload)> Frames)> SendAsync(string extensions, byte[][] frames)
    {
        if (overHttp == 3)
            return await SendOverHttp3Async(extensions, frames);
        bool isHttp2 = overHttp == 2;
        var connection = new EngineConnection(s_router, isHttp2);
        await connection.SendAsync(isHttp2 ? [.. FrameClient.Preface, .. FrameClient.Frame(FrameClient.Settings, 0, 0, [0, 4, 0x7F, 0, 0, 0]), .. FrameClient.Frame(FrameClient.WindowUpdate, 0, 0, [0x7F, 0, 0, 0]), .. Connect(extensions: extensions)] : Encoding.ASCII.GetBytes(Upgrade(with: extensions.Length > 0 ? $"Sec-WebSocket-Extensions: {extensions}\r\n" : "")));
        connection.TakeAnswer();
        var got = new List<byte>();
        bool isOver = false;
        foreach (byte[] frame in frames)
        {
            for (int at = 0; (at < frame.Length || at == 0) && !(isOver |= connection.Served.IsCompleted); at += 16_384)
            {
                byte[] piece = frame[at..Math.Min(frame.Length, at + 16_384)];
                await connection.SendAsync(isHttp2 ? FrameClient.Frame(FrameClient.Data, 0, 1, piece) : piece);
                while (connection.TakeAnswer() is { Length: > 0 } answer)
                    got.AddRange(answer);
            }
        }

        isOver |= connection.Served.IsCompleted;
        if (!isHttp2)
            return (isOver, Read([.. got]));
        List<(byte Type, byte Flags, int Stream, byte[] Payload)> data = [.. FrameClient.Read([.. got]).Where(static f => f.Type == FrameClient.Data)];
        return (isOver || data.Exists(static f => (f.Flags & FrameClient.EndStream) != 0), Read([.. data.SelectMany(static f => f.Payload)]));
    }

    /// <summary>The server answers elsewhere than in what sends: a ping behind the frames tells, by its answer, that it has done with them.</summary>
    private static async Task<(bool IsOver, List<(int Code, byte[] Payload)> Frames)> SendOverHttp3Async(string extensions, byte[][] frames)
    {
        byte[] mark = "the end"u8.ToArray();
        QuicInMemoryStream stream = new QuicInMemory(s_router).Open(window: 1 << 28);
        await stream.SendAsync(Http3Client.Block([Http3Client.Literal(":method", "CONNECT"), Http3Client.Literal(":protocol", "websocket"), Http3Client.Literal(":scheme", "https"), Http3Client.Literal(":path", "/ws"), Http3Client.Literal(":authority", "a"),
            Http3Client.Literal("sec-websocket-version", "13"), .. extensions.Length > 0 ? [Http3Client.Literal("sec-websocket-extensions", extensions)] : (byte[][])[]]));
        Task<byte[]>? taking = null;
        var got = new List<byte>();
        foreach (byte[] frame in frames.Append(Frame(Ping, mark)))
        {
            for (int at = 0; at < frame.Length || at == 0; at += 16_384)
            {
                Task sending = stream.SendAsync(Http3Client.Frame(Http3Client.Data, frame[at..Math.Min(frame.Length, at + 16_384)]));
                while (!sending.IsCompleted) // it answers meanwhile
                {
                    if (await Task.WhenAny(sending, taking ??= stream.TakeAsync()) == sending)
                        break;
                    if (await taking is not { Length: > 0 } answer)
                    {
                        await sending; // it has ended its side, and still takes what comes
                        break;
                    }

                    got.AddRange(answer);
                    taking = null;
                }
            }
        }

        while (true)
        {
            byte[] piece = await (taking ?? stream.TakeAsync());
            taking = null;
            got.AddRange(piece);
            bool isOver = piece.Length == 0;
            byte[] body = Http3Client.BodyOf(Http3Client.Read([.. got], isAll: isOver).Where(static f => f.Type == Http3Client.Data));
            if (isOver)
                return (true, Read(body));
            if (body.AsSpan().EndsWith(mark))
                return (false, [.. Read(body).SkipLast(1)]);
        }
    }

    private static byte[] Connect(string protocol = "websocket", string version = "13", string path = "/ws", string extensions = "") =>
        FrameClient.Frame(FrameClient.Headers, FrameClient.EndHeaders, 1, [.. FrameClient.Literal(":method", "CONNECT"), .. FrameClient.Literal(":protocol", protocol), .. FrameClient.Literal(":scheme", "http"), .. FrameClient.Literal(":path", path), .. FrameClient.Literal(":authority", "a"), .. FrameClient.Literal("sec-websocket-version", version), .. extensions.Length > 0 ? FrameClient.Literal("sec-websocket-extensions", extensions) : []]);

    /// <summary>RFC 8441: 3, the server says that it can; 4 and 5, how it is asked. Any 2xx would say that the socket is open.</summary>
    [Theory]
    [InlineData("websocket", "13", "/ws", 200)]
    [InlineData("websocket", "8", "/ws", 400)]
    [InlineData("websocket", "13", "/page", 400)]
    [InlineData("other", "13", "/ws", 405)]
    public async Task A_stream_becomes_a_WebSocket(string protocol, string version, string path, int status)
    {
        Assert.SkipUnless(overHttp == 2, "Of HTTP/2 alone.");
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. FrameClient.Preface, .. Connect(protocol, version, path)]);
        List<(byte Type, byte Flags, int Stream, byte[] Payload)> got = FrameClient.Read(connection.TakeAnswer());
        Assert.Contains("000800000001", Convert.ToHexString(got[0].Payload), StringComparison.Ordinal);
        byte[] head = got.Single(static f => f is { Type: FrameClient.Headers, Stream: 1 }).Payload;
        Assert.Equal(status, head[0] == 0x88 ? 200 : int.Parse(Encoding.ASCII.GetString(head, 2, 3), System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>It goes on while others are served beside it, and is told of the stop.</summary>
    [Fact]
    public async Task A_WebSocket_lives_among_requests_and_is_told_of_the_stop()
    {
        Assert.SkipUnless(overHttp == 2, "Of HTTP/2 alone.");
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. FrameClient.Preface, .. Connect(), .. FrameClient.Get(3, "/page")]);
        Assert.Contains(FrameClient.Read(connection.TakeAnswer()), static f => f is { Type: FrameClient.Data, Stream: 3 } && f.Payload.AsSpan().SequenceEqual("a page"u8));
        connection.Wait(20);
        Assert.False(connection.Served.IsCompleted);
        connection.Stop();
        connection.Wait(1);
        byte[] last = [.. FrameClient.Read(connection.TakeAnswer()).Where(static f => f is { Type: FrameClient.Data, Stream: 1 }).SelectMany(static f => f.Payload)];
        Assert.Equal([0x88, 2, 0x03, 0xE9], last);
        connection.Wait(10); // the client does not end its side: it is not waited for
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Null(connection.Aborted);
    }

    // ---- The handshake (4.2) -----------------------------------------------------------------------------------

    [Fact]
    public async Task The_handshake_of_the_RFC()
    {
        string answer = await EngineConnection.AnswerAsync(s_router, Upgrade());
        Assert.StartsWith("HTTP/1.1 101 Switching Protocols\r\n", answer);
        Assert.Contains("Sec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=\r\n", answer);
        Assert.Contains("Upgrade: websocket\r\n", answer);
        Assert.Contains("Connection: Upgrade\r\n", answer);
    }

    [Theory]
    [InlineData("Upgrade", "", 426)]
    [InlineData("Upgrade", "Upgrade: h2c\r\n", 426)]
    [InlineData("Connection", "", 426)]
    [InlineData("Connection", "Connection: keep-alive\r\n", 426)]
    [InlineData("Sec-WebSocket-Key", "")]
    [InlineData("Sec-WebSocket-Key", "Sec-WebSocket-Key: short\r\n")]
    [InlineData("Sec-WebSocket-Version", "", 426)]
    [InlineData("Sec-WebSocket-Version", "Sec-WebSocket-Version: 8\r\n", 426)]
    public async Task What_is_no_handshake_is_refused(string without, string with, int status = 400) =>
        Assert.StartsWith($"HTTP/1.1 {status} ", await EngineConnection.AnswerAsync(s_router, Upgrade(without, with)));

    // ---- Messages (5) ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(125)]
    [InlineData(126)]
    [InlineData(127)]
    [InlineData(4_096)]
    [InlineData(4_097)]
    [InlineData(65_535)]
    [InlineData(65_536)]
    [InlineData(1_000_000)]
    public async Task A_message_comes_back_whatever_its_length(int length)
    {
        var message = new byte[length];
        new Random(length).NextBytes(message);
        (int code, byte[] payload) = Assert.Single((await SendAsync(Frame(Binary, message))).Frames);
        Assert.Equal(Binary, code);
        Assert.True(message.AsSpan().SequenceEqual(payload));
    }

    /// <summary>They are read where they were received, each between two others, which have to stay as they are.</summary>
    [Fact]
    public async Task Messages_of_every_length_come_back_when_they_come_together()
    {
        byte[][] messages = [.. Enumerable.Range(0, 300).Select(static i =>
        {
            var message = new byte[i];
            new Random(i).NextBytes(message);
            return message;
        })];
        List<(int Code, byte[] Payload)> got = (await SendAsync([.. messages.Select(static m => Frame(Binary, m))])).Frames;
        Assert.Equal(messages, got.Select(static f => f.Payload));
    }

    [Fact]
    public async Task Messages_that_come_together_come_back_in_order() =>
        Assert.Equal(["0", "1", "2", "3"], (await SendAsync([.. Enumerable.Range(0, 4).SelectMany(static i => Frame(Text, $"{i}"))])).Frames.Select(static f => Encoding.UTF8.GetString(f.Payload)));

    /// <summary>5.4: one message, and what is told of the connection in between.</summary>
    [Fact]
    public async Task A_message_in_pieces_comes_back_whole()
    {
        (bool isOver, List<(int Code, byte[] Payload)> got) = await SendAsync(
            Frame(Text, "a\u00e9", isLast: false), Frame(Ping, "still there?"), Frame(Continuation, "", isLast: false), Frame(Continuation, "b"), Frame(Text, "next"));
        Assert.Equal([(Pong, "still there?"), (Text, "a\u00e9b"), (Text, "next")], got.Select(static f => (f.Code, Encoding.UTF8.GetString(f.Payload))));
        Assert.False(isOver);
    }

    /// <summary>5.6: a symbol may be cut between two frames.</summary>
    [Fact]
    public async Task A_symbol_in_two_pieces_is_one()
    {
        byte[] text = Encoding.UTF8.GetBytes("\u20ac\U0001F600");
        for (int cut = 0; cut <= text.Length; cut++)
        {
            (int code, byte[] payload) = Assert.Single((await SendAsync(Frame(Text, text[..cut], isLast: false), Frame(Continuation, text[cut..]))).Frames);
            Assert.Equal(Text, code);
            Assert.Equal(text, payload);
        }
    }

    [Fact]
    public async Task Frames_are_the_same_wherever_they_are_cut()
    {
        byte[] sent = [.. Frame(Text, "one"), .. Frame(Ping, "p"), .. Frame(Binary, new byte[200]), .. Frame(Text, "tw", isLast: false), .. Frame(Continuation, "o")];
        for (int cut = 1; cut < sent.Length; cut++)
        {
            List<(int Code, byte[] Payload)> got = (await SendAsync(sent[..cut], sent[cut..])).Frames;
            Assert.Equal([(Text, 3), (Pong, 1), (Binary, 200), (Text, 3)], got.Select(static f => (f.Code, f.Payload.Length)));
        }
    }

    // ---- What is wrong (5, 7.4.1 and 8.1) ----------------------------------------------------------------------

    public static TheoryData<string, int, byte[][]> Wrong => new()
    {
        { "5.1: no mask", 1002, [Frame(Text, [1], isMasked: false)] },
        { "5.2: a reserved bit", 1002, [Frame(Text, [], reserved: 0x40)] },
        { "5.2: the last reserved bit", 1002, [Frame(Text, [], reserved: 0x10)] },
        { "5.2: an unknown message", 1002, [Frame(3, [])] },
        { "5.2: an unknown control", 1002, [Frame(11, [])] },
        { "5.2: a length below 0", 1002, [[0x82, 0xFF, 0x80, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]] },
        { "5.4: the rest of nothing", 1002, [Frame(Continuation, [])] },
        { "5.4: a message among the pieces of another", 1002, [Frame(Text, "a", isLast: false), Frame(Text, "b")] },
        { "5.5: a control of more than 125 bytes", 1002, [Frame(Ping, new byte[126])] },
        { "5.5: a control in pieces", 1002, [Frame(Ping, "a", isLast: false)] },
        { "5.6: text that is none", 1007, [Frame(Text, [0xC0, 0xAF])] },
        { "5.6: half of a surrogate", 1007, [Frame(Text, [0xED, 0xA0, 0x80])] },
        { "5.6: a symbol that is cut at the end", 1007, [Frame(Text, [0xE2, 0x82], isLast: false), Frame(Continuation, [])] },
        { "7.1.5: a close of one byte", 1002, [Frame(Close, [3])] },
        { "7.1.6: a reason that is no text", 1007, [Frame(Close, [0x03, 0xE8, 0xFF])] },
        { "7.4.1: 1005 is never sent", 1002, [Frame(Close, [0x03, 0xED])] },
        { "7.4.1: 1006 is never sent", 1002, [Frame(Close, [0x03, 0xEE])] },
        { "7.4.2: 999", 1002, [Frame(Close, [0x03, 0xE7])] },
        { "7.4.2: 2000", 1002, [Frame(Close, [0x07, 0xD0])] },
        { "7.4.2: 5000", 1002, [Frame(Close, [0x13, 0x88])] },
        { "10.4: a message larger than is held", 1009, [Frame(Binary, new byte[1_048_577])] },
        { "10.4: the same in pieces", 1009, [Frame(Binary, new byte[600_000], isLast: false), Frame(Continuation, new byte[600_000])] },
    };

    [Theory]
    [MemberData(nameof(Wrong))]
    public async Task What_is_wrong_ends_the_connection(string what, int code, byte[][] frames)
    {
        (bool isOver, List<(int Code, byte[] Payload)> got) = await SendAsync([.. frames, Frame(Text, "ignored")]);
        (int last, byte[] payload) = Assert.Single(got);
        Assert.True((Close, code) == (last, BinaryPrimitives.ReadUInt16BigEndian(payload)), $"{what}: {last}, {Convert.ToHexString(payload)}");
        Assert.True(isOver);
    }

    /// <summary>5.5.1 and 7.4: the server answers with the code that it was given, and then says nothing more.</summary>
    [Theory]
    [InlineData(1000)]
    [InlineData(1001)]
    [InlineData(1011)]
    [InlineData(3000)]
    [InlineData(4999)]
    [InlineData(-1, 1000)] // none
    public async Task A_client_that_closes_is_answered(int code, int answered = 0)
    {
        byte[] payload = code < 0 ? [] : [(byte)(code >> 8), (byte)code, .. "bye"u8];
        (bool isOver, List<(int Code, byte[] Payload)> got) = await SendAsync([.. Frame(Text, "last"), .. Frame(Close, payload), .. Frame(Text, "ignored")]);
        Assert.Equal([Text, Close], got.Select(static f => f.Code));
        Assert.Equal(answered == 0 ? code : answered, BinaryPrimitives.ReadUInt16BigEndian(got[1].Payload));
        Assert.True(isOver);
    }

    // ---- Compressed messages (RFC 7692) -------------------------------------------------------------------------

    private const string Deflate = "permessage-deflate";

    /// <summary>7.2.3: the examples of the RFC, all of which say "Hello".</summary>
    [Theory]
    [InlineData("C107 F248 CDC9 C907 00")] // one frame
    [InlineData("4103 F248 CD, 8004 C9C9 0700")] // two
    [InlineData("C10B 0005 00FA FF48 656C 6C6F 00")] // a block without compression
    [InlineData("C108 F348 CDC9 C907 0000")] // the last block of a stream
    [InlineData("C10D F248 0500 0000 FFFF CAC9 C907 00")] // two blocks
    public async Task The_messages_of_the_RFC(string frames)
    {
        (bool isOver, List<(int Code, byte[] Payload)> got) = await SendAsync(Deflate, [.. frames.Split(',').Select(static f => Masked(Convert.FromHexString(f.Replace(" ", "", StringComparison.Ordinal))))]);
        Assert.Equal((Text, "Hello"), (Assert.Single(got).Code, Encoding.UTF8.GetString(got[0].Payload)));
        Assert.False(isOver);
    }

    private static byte[] Masked(byte[] frame) => [frame[0], (byte)(frame[1] | 0x80), 0, 0, 0, 0, .. frame[2..]];

    private static byte[] Deflated(byte[] text)
    {
        var into = new MemoryStream();
        using (var stream = new System.IO.Compression.DeflateStream(into, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            stream.Write(text);
        return [.. into.ToArray(), 0]; // the last block of a stream, then the beginning of the one that the RFC adds
    }

    private static byte[] Inflated(byte[] compressed)
    {
        var text = new MemoryStream();
        using var stream = new System.IO.Compression.DeflateStream(new MemoryStream([.. compressed, 0, 0, 0xFF, 0xFF, 1, 0, 0, 0xFF, 0xFF]), System.IO.Compression.CompressionMode.Decompress);
        stream.CopyTo(text);
        return text.ToArray();
    }

    /// <summary>What is worth it goes back compressed, each message by itself.</summary>
    [Theory]
    [InlineData(200)]
    [InlineData(5_000)]
    [InlineData(1_000_000)]
    public async Task A_long_text_goes_back_compressed(int length)
    {
        byte[] text = [.. Enumerable.Range(0, length).Select(static i => (byte)('a' + i % 7 * (i % 31) % 26))];
        (_, List<(int Code, byte[] Payload)> got) = await SendAsync(Deflate, [Frame(Text, Deflated(text), reserved: 0x40), Frame(Text, text)]);
        Assert.Equal([Text | 0x40, Text | 0x40], got.Select(static f => f.Code));
        Assert.All(got, f => Assert.True(f.Payload.Length < length && Inflated(f.Payload).AsSpan().SequenceEqual(text)));
    }

    [Fact]
    public async Task What_does_not_compress_goes_back_as_it_is()
    {
        var noise = new byte[10_000];
        new Random(5).NextBytes(noise);
        (_, List<(int Code, byte[] Payload)> got) = await SendAsync(Deflate, [Frame(Binary, noise), Frame(Binary, Deflated(noise), reserved: 0x40)]);
        Assert.All(got, f => Assert.True(f.Code == Binary && f.Payload.AsSpan().SequenceEqual(noise)));
        Assert.Equal(2, got.Count);
    }

    public static TheoryData<string, int, byte[][]> WronglyCompressed => new()
    {
        { "no deflate at all", 1007, [Frame(Text, [0xFF, 0xFF, 0xFF], reserved: 0x40)] },
        { "text that is none", 1007, [Frame(Text, Deflated([0xC0, 0xAF]), reserved: 0x40)] },
        { "10 MB in 10 KB", 1009, [Frame(Binary, Deflated(new byte[10_000_000]), reserved: 0x40)] },
        { "6.1: a compressed control", 1002, [Frame(Ping, [], reserved: 0x40)] },
        { "6.1: only the first frame says it", 1002, [Frame(Text, [0xF2], isLast: false, reserved: 0x40), Frame(Continuation, [0x48], reserved: 0x40)] },
        { "another reserved bit", 1002, [Frame(Text, [], reserved: 0x20)] },
    };

    /// <summary>A message that is large once out of its compression, and not too large. What many of them make the server hold together is in the tests of its resilience.</summary>
    [Fact]
    public async Task A_message_that_grows_to_nearly_the_most_is_taken()
    {
        byte[] bomb = Deflated(new byte[900_000]);
        (bool isOver, List<(int Code, byte[] Payload)> got) = await SendAsync(Deflate, [Frame(Binary, bomb, reserved: 0x40)]);
        Assert.False(isOver, "a message under MostBytes should not close the connection");
        Assert.Equal(Binary | 0x40, Assert.Single(got).Code);
    }

    [Theory]
    [MemberData(nameof(WronglyCompressed))]
    public async Task What_is_wrongly_compressed_ends_the_connection(string what, int code, byte[][] frames)
    {
        (bool isOver, List<(int Code, byte[] Payload)> got) = await SendAsync(Deflate, frames);
        Assert.True((Close, code) == (Assert.Single(got).Code, BinaryPrimitives.ReadUInt16BigEndian(got[0].Payload)), what);
        Assert.True(isOver);
    }

    /// <summary>7.1: the first offer that can be taken is, and one that is not understood is not.</summary>
    [Theory]
    [InlineData(Deflate, "")]
    [InlineData("Permessage-Deflate; client_max_window_bits", "")]
    [InlineData(Deflate + "; client_max_window_bits=10; server_no_context_takeover; client_no_context_takeover", "")]
    [InlineData(Deflate + "; server_max_window_bits=10", "; server_max_window_bits=10")]
    [InlineData(Deflate + "; server_max_window_bits=\"12\"", "; server_max_window_bits=12")]
    [InlineData(Deflate + "; server_max_window_bits=8, " + Deflate, "")]
    [InlineData("x-other, " + Deflate + "; x-unknown, " + Deflate + "; server_max_window_bits=9", "; server_max_window_bits=9")]
    [InlineData("x-other", null)]
    [InlineData(Deflate + "; server_max_window_bits", null)]
    [InlineData(Deflate + "; server_max_window_bits=16", null)]
    [InlineData(Deflate + "; server_max_window_bits=010", null)]
    [InlineData(Deflate + "; client_max_window_bits=7", null)]
    [InlineData(Deflate + "; server_no_context_takeover=1", null)]
    [InlineData(Deflate + "; client_max_window_bits; client_max_window_bits", null)]
    [InlineData("", null)]
    public async Task Compression_is_agreed_on(string offers, string? window)
    {
        string answer = await EngineConnection.AnswerAsync(s_router, Upgrade(with: $"Sec-WebSocket-Extensions: {offers}\r\n"));
        if (window is null)
            Assert.DoesNotContain("Extensions", answer);
        else
            Assert.Contains($"Sec-WebSocket-Extensions: {Deflate}; server_no_context_takeover; client_no_context_takeover{window}\r\n", answer);
    }
}
