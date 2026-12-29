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
internal readonly record struct Sent(Told What, QuicStream? Stream = null, long Start = 0, long End = 0, bool IsLast = false);

/// <summary>The packets that were sent of one row of numbers, and that the client has not said that it has. Two rings, which make nothing anew once they are large enough.</summary>
internal sealed class SentPackets
{
    private struct Packet
    {
        public long First, Time; // of what it told, and when it left
        public int Count, Size;
        public bool IsThere, IsEliciting;
    }

    private Packet[] _packets = new Packet[16];
    private Sent[] _told = new Sent[32];
    private long _first, _firstTold, _nextTold;
    private int _count; // of what the packet that is being made tells

    /// <summary>The number of the next packet.</summary>
    public long Next { get; private set; }

    /// <summary>The first that is still there, or <see cref="Next"/>.</summary>
    public long First => _first;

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
    public void Close(long time, int size, bool isEliciting)
    {
        if (Next - _first == _packets.Length)
        {
            var larger = new Packet[2 * _packets.Length];
            for (long i = _first; i < Next; i++)
                larger[i & (larger.Length - 1)] = _packets[i & (_packets.Length - 1)];
            _packets = larger;
        }

        _packets[Next++ & (_packets.Length - 1)] = new Packet { First = _nextTold - _count, Count = _count, Time = time, Size = size, IsThere = true, IsEliciting = isEliciting };
        _count = 0;
    }

    /// <summary>Takes a packet out. False when it is not there, or no more. What it told is to be read before another is sent.</summary>
    public bool TryTake(long number, out long first, out int count)
    {
        (first, count) = (0, 0);
        if (number < _first || number >= Next)
            return false;
        ref Packet packet = ref _packets[number & (_packets.Length - 1)];
        if (!packet.IsThere)
            return false;
        packet.IsThere = false;
        (first, count) = (packet.First, packet.Count);
        return true;
    }

    public Sent this[long told] => _told[told & (_told.Length - 1)];

    /// <summary>Forgets the packets that were taken, up to the first that is there.</summary>
    public void Trim()
    {
        for (; _first < Next; _first++)
        {
            ref Packet packet = ref _packets[_first & (_packets.Length - 1)];
            if (packet.IsThere)
                return;
            for (; _firstTold < packet.First + packet.Count; _firstTold++)
                _told[_firstTold & (_told.Length - 1)] = default; // and not the stream that it was of
        }
    }
}
