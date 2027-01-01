using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using Evariops.Http.Hosting;

namespace Evariops.Http.Tests.Server;

public sealed class SocketWriterOfThisSystemTests() : SocketWriterTests(0);

/// <summary>As on Windows, and with less: the pieces of a body are cut, and go with the end of one another.</summary>
public sealed class SocketWriterByPiecesTests() : SocketWriterTests(50_001);

/// <summary>What is sent over a socket of .NET, through a pipe or from where it is: it comes whole and in its order, and what is lent is back only once nobody reads it.</summary>
public abstract class SocketWriterTests(int mostAtOnce) : IAsyncLifetime
{
    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    private readonly Pipe _pipe = new(new PipeOptions(pauseWriterThreshold: 64 * 1024, resumeWriterThreshold: 32 * 1024, readerScheduler: PipeScheduler.Inline, writerScheduler: PipeScheduler.Inline, useSynchronizationContext: false));
    private Socket _server = null!, _client = null!;
    private SocketWriter _writer = null!;
    private Task<bool> _sending = null!;

    public async ValueTask InitializeAsync()
    {
        using var listener = new Socket(SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        listener.Listen();
        _client = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 16 * 1024 };
        Task<Socket> accepting = listener.AcceptAsync(Cancelled).AsTask();
        await _client.ConnectAsync(listener.LocalEndPoint!, Cancelled);
        _server = await accepting;
        _server.SendBufferSize = 16 * 1024;
        _writer = new SocketWriter(_pipe.Writer, mostAtOnce);
        _sending = _writer.SendAsync(_server, _pipe.Reader);
    }

    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        _client.Dispose();
        _server.Dispose();
        return default;
    }

    private async Task<byte[]> ReceiveAsync(int count)
    {
        var bytes = new byte[count];
        for (int at = 0; at < count;)
        {
            int some = await _client.ReceiveAsync(bytes.AsMemory(at), Cancelled);
            Assert.True(some > 0);
            at += some;
        }

        return bytes;
    }

    /// <summary>Pieces of any length, before or behind what is written, in arrays or not.</summary>
    [Fact]
    public async Task All_of_it_comes_in_its_order()
    {
        var random = new Random(1);
        int[] lengths = [0, 1, 9, 100, 4096, 16_384, 40_000, 70_000, 300_000];
        byte[] all = new byte[1 << 22];
        random.NextBytes(all);
        var expected = new List<byte>();
        Task<byte[]>? receiving = null;
        for (int i = 0; i < 300; i++)
        {
            if (random.Next(2) == 0)
            {
                byte[] text = all[..random.GetItems(lengths, 1)[0]];
                _writer.Write(text);
                expected.AddRange(text);
            }

            ReadOnlyMemory<byte>[] pieces = new ReadOnlyMemory<byte>[random.Next(1, 6)];
            foreach (ref ReadOnlyMemory<byte> piece in pieces.AsSpan())
            {
                int length = random.GetItems(lengths, 1)[0];
                piece = all.AsMemory(random.Next(all.Length - length), length);
                expected.AddRange(piece.Span);
            }

            if (random.Next(10) == 0)
                pieces[0] = new Elsewhere(pieces[0].ToArray()).Memory;
            ValueTask<FlushResult> sending = _writer.SendAsync(pieces);
            receiving = ReceiveAsync(expected.Count);
            Assert.False((await sending).IsCompleted);
            byte[] got = await receiving;
            Assert.True(got.AsSpan().SequenceEqual(expected.ToArray()), $"{i}: {string.Join(' ', pieces.Select(static p => p.Length))}");
            expected.Clear();
        }

        await _writer.CompleteAsync();
        Assert.True(await _sending);
    }

    /// <summary>Memory that is in no array: .NET sends one such piece, and not several.</summary>
    private sealed class Elsewhere(byte[] bytes) : MemoryManager<byte>
    {
        public override Span<byte> GetSpan() => bytes;

        public override MemoryHandle Pin(int elementIndex = 0) => bytes.AsMemory(elementIndex).Pin();

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }

    /// <summary>A client that takes nothing has the server wait, until it takes all of it, leaves, or is cut.</summary>
    [Theory]
    [InlineData("takes")]
    [InlineData("leaves")]
    [InlineData("is cut")]
    public async Task What_is_lent_is_back_once_nobody_reads_it(string what)
    {
        byte[] body = new byte[20_000_000]; // more than any system keeps
        _writer.Write("head"u8);
        Task<FlushResult> sending = _writer.SendAsync((ReadOnlyMemory<byte>[])[body]).AsTask();
        await Task.Delay(50, Cancelled);
        Assert.False(sending.IsCompleted);
        if (what == "takes")
            await ReceiveAsync(4 + body.Length);
        else if (what == "leaves")
            _client.Close(0);
        else
            _server.Close(0);
        Assert.Equal(what != "takes", (await sending.WaitAsync(TimeSpan.FromSeconds(10), Cancelled)).IsCompleted);

        // Nothing waits for one that sends no more
        if (what != "takes")
            Assert.True((await _writer.SendAsync((ReadOnlyMemory<byte>[])[body]).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Cancelled)).IsCompleted);
    }
}
