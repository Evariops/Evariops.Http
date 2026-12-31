using Evariops.Http.Buffers;
using Evariops.Http.Http3;
using Evariops.Http.Quic;
using Evariops.Http.Tests.Http3;
using static Evariops.Http.Conformance.QuicClient;

namespace Evariops.Http.Conformance;

/// <summary>What a connection of QUIC holds counts with that of all the others (<see cref="HeldBytes"/>), whose bound is made small here: these tests run alone.</summary>
[Collection(nameof(Alone))]
public sealed class QuicMemory(CnsaIdentity cnsa) : IClassFixture<CnsaIdentity>, IDisposable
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
        QuicClient client = new QuicClient(cnsa.Identity, new QuicLimits(ConnectionWindow: 1 << 20, StreamWindow: 512 * 1024, OneWayStreamWindow: 4_000, Streams: 8, OneWayStreams: 3, IdleTimeout: 30_000)).Connect();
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

    /// <summary>What nobody changes takes no memory, and its writer waits all the same once the client has too much to take.</summary>
    [Fact]
    public async Task What_stays_as_it_is_counts_for_nothing()
    {
        using QuicClient client = Client();
        client.Say(Stream(0, 0, [1]));
        IQuicStream stream = (await client.Link.AcceptAsync())!;
        long before = HeldBytes.Now;
        byte[] bytes = new byte[2 * Room];
        Assert.True(stream.WriteAsync(new QuicPiece(bytes)).IsCompletedSuccessfully);
        Assert.Equal(before, HeldBytes.Now);
        ValueTask room = stream.WriteAsync(new QuicPiece(bytes));
        Assert.False(room.IsCompleted);
        client.Dispose();
        await Assert.ThrowsAnyAsync<IOException>(async () => await room);
    }

    /// <summary>A copy is counted for the memory that it takes, and not for its bytes alone. One of nothing takes none, and nothing is left once the client has it all.</summary>
    [Theory]
    [InlineData(0, 0)]
    [InlineData(20_000, 32 * 1024)]
    [InlineData(70_000, 128 * 1024)]
    public async Task What_is_copied_counts_for_what_it_takes(int length, int cost)
    {
        using QuicClient client = Client();
        client.Say(Stream(0, 0, [1]));
        IQuicStream stream = (await client.Link.AcceptAsync())!;
        long before = HeldBytes.Now;
        Assert.Equal(Outgoing.CostOf(length), cost);
        for (int i = 0; i < 1000 && length == 0; i++)
            Assert.True(stream.WriteAsync(default, isLast: false).IsCompletedSuccessfully);
        Assert.True(stream.WriteAsync(new byte[length], isLast: false).IsCompletedSuccessfully);
        Assert.InRange(HeldBytes.Now - before, cost, 2 * cost); // by steps
    }

    /// <summary>What is written is kept for as long as there is room for it. Past that, its writer waits for the client.</summary>
    [Fact]
    public async Task What_is_written_waits_with_its_writer_when_there_is_no_room()
    {
        using QuicClient client = Client();
        client.Say(Stream(0, 0, [1]));
        IQuicStream stream = (await client.Link.AcceptAsync())!;
        ValueTask kept = stream.WriteAsync(new byte[Room / 2], isLast: false);
        Assert.True(kept.IsCompletedSuccessfully);
        ValueTask waits = stream.WriteAsync(new byte[Room], isLast: false);
        Assert.False(waits.IsCompleted);
        client.Dispose();
        await Assert.ThrowsAnyAsync<IOException>(async () => await waits);
    }
}

[CollectionDefinition(nameof(Alone), DisableParallelization = true)]
public sealed class Alone;
