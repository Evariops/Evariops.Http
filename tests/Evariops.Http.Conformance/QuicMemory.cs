using Evariops.Http.Buffers;
using Evariops.Http.Http3;
using Evariops.Http.Quic;
using static Evariops.Http.Conformance.QuicClient;

namespace Evariops.Http.Conformance;

/// <summary>What a connection of QUIC holds counts with that of all the others (<see cref="HeldBytes"/>), whose bound is made small here: these tests run alone.</summary>
[Collection(nameof(Alone))]
public sealed class QuicMemory(StrictIdentity strict) : IClassFixture<StrictIdentity>, IDisposable
{
    private const int Room = 256 * 1024;

    private readonly long _most = HeldBytes.Most, _before = HeldBytes.Now;

    public void Dispose()
    {
        HeldBytes.Most = _most;
        Assert.Equal(_before, HeldBytes.Now);
    }

    private QuicClient Client()
    {
        QuicClient client = new QuicClient(strict.Identity, new QuicLimits(ConnectionWindow: 1 << 20, StreamWindow: 512 * 1024, OneWayStreamWindow: 4_000, Streams: 8, OneWayStreams: 3, IdleTimeout: 30_000)).Connect();
        HeldBytes.Most = HeldBytes.Now + Room;
        return client;
    }

    /// <summary>What comes and is not read is refused past that: its stream ends, and who reads it learns it.</summary>
    [Fact]
    public async Task What_comes_and_is_not_read_has_a_bound()
    {
        using QuicClient client = Client();
        byte[] piece = new byte[1000];
        for (int i = 0; i < 400; i++)
            client.Say(Stream(0, 1000L * i, piece));
        Assert.Equal([0, (long)Http3Error.ExcessiveLoad], Assert.Single(client.Heard, static h => h.Type == FrameType.StopSending).Numbers);
        IQuicStream stream = (await client.Link.AcceptAsync())!;
        await Assert.ThrowsAnyAsync<IOException>(async () => await stream.ReadAsync(new byte[10]));

        // Another stream has room again
        client.Say(Stream(4, 0, piece));
        IQuicStream other = (await client.Link.AcceptAsync())!;
        Assert.Equal(1000, await other.ReadAsync(new byte[1000]));
    }

    /// <summary>What is written is copied for as long as there is room, and lent then: its writer waits for the client.</summary>
    [Fact]
    public async Task What_is_written_waits_with_its_writer_when_there_is_no_room()
    {
        using QuicClient client = Client();
        client.Say(Stream(0, 0, [1]));
        IQuicStream stream = (await client.Link.AcceptAsync())!;
        ValueTask copied = stream.WriteAsync(new byte[Room - 64 * 1024], isLast: false);
        Assert.True(copied.IsCompletedSuccessfully);
        ValueTask lent = stream.WriteAsync(new byte[Room], isLast: false);
        Assert.False(lent.IsCompleted);
        client.Dispose();
        await Assert.ThrowsAnyAsync<IOException>(async () => await lent);
    }
}

[CollectionDefinition(nameof(Alone), DisableParallelization = true)]
public sealed class Alone;
