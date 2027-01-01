namespace Evariops.Http.Quic;

/// <summary>Something that a packet has told the client, which is told again if the packet is lost.</summary>
internal enum Told : byte
{
    Acknowledgment,
    Crypto,
    StreamData,
    StreamRoom,
    StreamReset,
    StreamStop,
    Room,
    Streams,
    OneWayStreams,
    HandshakeDone,
    RetiredId,
}

/// <param name="What">What it is.</param>
/// <param name="Stream">Of which stream.</param>
/// <param name="Start">From where on, of bytes; or the number that was told.</param>
/// <param name="End">Up to where.</param>
/// <param name="IsLast">Whether the stream ends there.</param>
/// <param name="Turn">Which of those that its object served, one after the other.</param>
internal readonly record struct Sent(Told What, QuicStream? Stream = null, long Start = 0, long End = 0, bool IsLast = false, uint Turn = 0);

/// <param name="First">Where what it told begins, for the <see cref="SentPackets"/> that has it.</param>
/// <param name="Count">How much it told.</param>
/// <param name="Size">Its bytes.</param>
/// <param name="Time">When it left.</param>
/// <param name="IsEliciting">Whether the client is to say that it has it.</param>
/// <param name="IsMarked">Whether it said that routers may mark it.</param>
internal readonly record struct SentPacket(long First, int Count, int Size, long Time, bool IsEliciting, bool IsMarked);

/// <summary>
/// The packets that were sent of one row of numbers, until the client has said that it has them, or they are lost. Two rings, which make nothing anew once they are large
/// enough.
/// </summary>
internal sealed class SentPackets
{
    private (SentPacket Sent, bool IsThere)[] _packets = new (SentPacket, bool)[16];
    private Sent[] _told = new Sent[32];
    private long _first, _firstTold, _nextTold;
    private int _count; // of what the packet that is being made tells

    /// <summary>The number of the next packet.</summary>
    public long Next { get; private set; }

    /// <summary>The first that is still there, or <see cref="Next"/>.</summary>
    public long First => _first;

    /// <summary>The bytes of those that the client is to say that it has.</summary>
    public long Flying { get; private set; }

    /// <summary>When the last of them left.</summary>
    public long LastEliciting { get; private set; }

    /// <summary>The packet that is being made tells this.</summary>
    public void Add(in Sent told)
    {
        if (_nextTold - _firstTold == _told.Length)
        {
            var larger = new Sent[2 * _told.Length];
            for (long i = _firstTold; i < _nextTold; i++)
                larger[i & (larger.Length - 1)] = _told[i & (_told.Length - 1)];
            _told = larger;
        }

        _told[_nextTold++ & (_told.Length - 1)] = told;
        _count++;
    }

    /// <summary>That packet leaves.</summary>
    public void Close(long time, int size, bool isEliciting, bool isMarked = false)
    {
        Put(new SentPacket(_nextTold - _count, _count, size, time, isEliciting, isMarked), isThere: true);
        _count = 0;
        if (isEliciting)
            (Flying, LastEliciting) = (Flying + size, time);
    }

    /// <summary>The next number is that of no packet.</summary>
    public void LeaveOut() => Put(new SentPacket(_nextTold, 0, 0, 0, IsEliciting: false, IsMarked: false), isThere: false);

    private void Put(in SentPacket packet, bool isThere)
    {
        if (Next - _first == _packets.Length)
        {
            var larger = new (SentPacket, bool)[2 * _packets.Length];
            for (long i = _first; i < Next; i++)
                larger[i & (larger.Length - 1)] = _packets[i & (_packets.Length - 1)];
            _packets = larger;
        }

        _packets[Next++ & (_packets.Length - 1)] = (packet, isThere);
    }

    /// <summary>A packet, if it is still there.</summary>
    public bool TryGet(long number, out SentPacket packet)
    {
        packet = default;
        if (number < _first || number >= Next)
            return false;
        (packet, bool isThere) = _packets[number & (_packets.Length - 1)];
        return isThere;
    }

    /// <summary>Takes out one that is there. What it told may be read until another is sent, or <see cref="Trim"/>.</summary>
    public void Remove(long number)
    {
        ref (SentPacket Sent, bool IsThere) packet = ref _packets[number & (_packets.Length - 1)];
        packet.IsThere = false;
        if (packet.Sent.IsEliciting)
            Flying -= packet.Sent.Size;
    }

    /// <summary>What a packet told, from its <see cref="SentPacket.First"/> on.</summary>
    public Sent this[long told] => _told[told & (_told.Length - 1)];

    /// <summary>Forgets the packets that were taken, up to the first that is there.</summary>
    public void Trim()
    {
        for (; _first < Next; _first++)
        {
            (SentPacket packet, bool isThere) = _packets[_first & (_packets.Length - 1)];
            if (isThere)
                return;
            for (; _firstTold < packet.First + packet.Count; _firstTold++)
                _told[_firstTold & (_told.Length - 1)] = default; // and not the stream that it was of
        }
    }

    /// <summary>Forgets all of them.</summary>
    public void Clear()
    {
        for (long number = _first; number < Next; number++)
            _packets[number & (_packets.Length - 1)].IsThere = false;
        Trim();
        Flying = 0;
    }
}
