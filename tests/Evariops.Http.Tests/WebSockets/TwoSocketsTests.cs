using System.IO.Pipelines;
using System.Text;
using Evariops.Http.WebSockets;

namespace Evariops.Http.Tests.WebSockets;

/// <summary>Two clients that one piece of code serves, as a room does that has several: what one says is not written over by the other.</summary>
public sealed class TwoSocketsTests
{
    /// <summary>A socket whose client has sent these messages already.</summary>
    private static async Task<WebSocketLink> NewAsync(params string[] messages)
    {
        var sent = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
        foreach (string message in messages)
        {
            byte[] text = Encoding.UTF8.GetBytes(message);
            byte[] length = text.Length < 126 ? [(byte)(0x80 | text.Length)] : [0x80 | 126, (byte)(text.Length >> 8), (byte)text.Length];
            await sent.Writer.WriteAsync((byte[])[0x81, .. length, 1, 2, 3, 4, .. text.Select(static (b, i) => (byte)(b ^ (i % 4 + 1)))]);
        }

        ReadResult read = await sent.Reader.ReadAsync();
        return new WebSocketLink(sent.Reader, new Pipe().Writer, read.Buffer, watch: null, stream: null, window: 0, WebSocketAcceptContext.Default);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(4096)]
    [InlineData(5000)]
    public async Task What_one_client_says_is_there_while_another_is_read(int length)
    {
        string mine = new('a', length), others = new('b', length);
        using WebSocketLink one = await NewAsync(mine), other = await NewAsync(others);
        Assert.True(one.TryRead(out _, out ReadOnlySpan<byte> first));
        Assert.True(other.TryRead(out _, out ReadOnlySpan<byte> second));
        Assert.Equal((mine, others), (Encoding.UTF8.GetString(first), Encoding.UTF8.GetString(second)));
    }

    [Fact]
    public async Task Each_message_is_read_in_its_turn()
    {
        string[] all = ["one", "", new('x', 3000), "two", new('y', 9000), "three"];
        using WebSocketLink link = await NewAsync(all);
        var got = new List<string>();
        do
        {
            while (link.TryRead(out _, out ReadOnlySpan<byte> message))
                got.Add(Encoding.UTF8.GetString(message));
        }
        while (got.Count < all.Length && await link.WaitAsync());
        Assert.Equal(all, got);
    }
}
