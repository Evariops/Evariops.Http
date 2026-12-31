using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using Evariops.IO.Rings.Network;
using static Evariops.Http.Tests.Http2.LentBodyTests;

namespace Evariops.Http.Tests.Http1;

/// <summary>What a ring sends from where it is, when the server has made it: that lies in memory of the pool, which is another response's once it has left, and not before.</summary>
public sealed class LentBodyTests
{
    private static readonly byte[] s_static = new byte[200_000];

    [Theory]
    [InlineData("/text")]
    [InlineData("/sequence")]
    [InlineData("/later")]
    public async Task What_is_given_away_is_nobody_elses_before_it_has_left(string path)
    {
        const int Length = 200_000;
        var ring = new SlowRing();
        var connection = new EngineConnection(new Router()
            .MapGet("/text", static x => x.Response.Text(new string('a', Length)))
            .MapGet("/later", static async x =>
            {
                await Task.Yield();
                x.Response.Text(new string('a', Length));
            })
            .MapGet("/sequence", static x => x.Response.Send("text/plain"u8, Halves(Of((byte)'a', Length))))
            .MapGet("/static", static x => x.Response.SendStatic("text/plain"u8, s_static)), ring: ring);
        await connection.SendAsync($"GET {path} HTTP/1.1\r\nHost: a\r\n\r\nGET /static HTTP/1.1\r\nHost: a\r\n\r\n");
        for (int i = 0; i < 2; i++)
        {
            await ring.IsHeld.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Scribble();
            byte[] all = ring.Take();
            int start = all.AsSpan().IndexOf("\r\n\r\n"u8) + 4;
            Assert.StartsWith("HTTP/1.1 200 ", Encoding.ASCII.GetString(all, 0, start));
            Assert.Equal(Length, all.Length - start);
            Assert.False(all.AsSpan(start).ContainsAnyExcept(i == 0 ? (byte)'a' : (byte)0));
        }

        await connection.LeaveAsync();
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    /// <summary>A ring whose client is slow: what it is lent is read once it is told to.</summary>
    private sealed class SlowRing : IRingConnection
    {
        private readonly Pipe _written = new(new PipeOptions(pauseWriterThreshold: 0, useSynchronizationContext: false));
        private ReadOnlyMemory<byte>[] _pieces = [];
        private TaskCompletionSource<FlushResult> _over = new();
        private TaskCompletionSource _isHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public PipeWriter Output => _written.Writer;

        public Task IsHeld => _isHeld.Task;

        public ValueTask<FlushResult> WriteLentAsync(ReadOnlyMemory<byte> memory, CancellationToken cancellationToken = default) => WriteLentAsync(new ReadOnlySpan<ReadOnlyMemory<byte>>(in memory), cancellationToken);

        public ValueTask<FlushResult> WriteLentAsync(ReadOnlySpan<ReadOnlyMemory<byte>> pieces, CancellationToken cancellationToken = default)
        {
            _pieces = pieces.ToArray();
            _over = new TaskCompletionSource<FlushResult>();
            _isHeld.SetResult();
            return new ValueTask<FlushResult>(_over.Task);
        }

        /// <summary>What was written and what is lent, that is the server's again: it goes on in here.</summary>
        public byte[] Take()
        {
            foreach (ReadOnlyMemory<byte> piece in _pieces)
                Output.Write(piece.Span);
            Assert.True(Output.FlushAsync().IsCompleted);
            Assert.True(_written.Reader.TryRead(out ReadResult read));
            byte[] all = read.Buffer.ToArray();
            _written.Reader.AdvanceTo(read.Buffer.End);
            _isHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _over.SetResult(default);
            return all;
        }

        public IPEndPoint? LocalAddress => null;

        public IPEndPoint? RemoteAddress => null;

        public long? BytesAcknowledged => null;

        public long? BytesReceived => null;

        public CancellationToken Closed => default;

        public PipeReader Input => throw new NotSupportedException();

        public ValueTask<int> ReadIntoAsync(Memory<byte> destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void EndSending() => throw new NotSupportedException();

        public void Abort(string reason) => throw new NotSupportedException();

        public ValueTask DisposeAsync() => default;
    }
}
