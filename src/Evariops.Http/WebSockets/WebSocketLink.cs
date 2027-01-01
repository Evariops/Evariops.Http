using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.IO.Pipelines;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Unicode;
using Evariops.Http.Buffers;
using Evariops.Http.Hosting;
using Evariops.Http.Protocol;

namespace Evariops.Http.WebSockets;

/// <summary>
/// The server's side of a connection of WebSockets (RFC 6455): messages come whole, however they were cut into frames, and each is written as one
/// frame. Pings and the end are answered here, and a client that is silent for long is asked whether it is there: one that has vanished is not waited for. What was written leaves when the connection has no
/// more messages to give.
/// </summary>
public sealed class WebSocketLink : IDisposable
{
    private const int Small = 4096;
    private const int MostUnflushed = 256 * 1024; // of what is written: past that it leaves before another message is given
    private const int MostHeader = 14;
    private const int Close = 8, Ping = 9, Pong = 10;

    /// <summary>A ping that says nothing more.</summary>
    internal static ReadOnlySpan<byte> PingFrame => [0x80 | Ping, 0];

    private readonly PipeReader _input;
    private readonly PipeWriter _output;
    private readonly ConnectionWatch? _watch; // null: the connection carries other things too, and is not this one's to watch
    private readonly StreamExchange? _stream; // then, what it is of that connection
    private bool _isToldToStop;
    private bool _isAsked;          // the client, whether it is there: nothing came since
    private ReadOnlySequence<byte> _buffer;
    private int _at;                // of its first segment, used already
    private PooledBuffer? _message; // the last one, until the next is read
    private int _fragmented;        // the kind of the message whose frames are coming, or 0
    private HeldShare _share;       // of these two, and of what came and is no whole frame yet
    private bool _waitsForRest;     // of a message that is large already
    private int _unsent;            // written since what was written last left
    private bool _isFull;           // of that: messages may wait in the buffer, for it to leave
    private bool _isOver, _unflushed = true;
    private readonly int _most;     // bytes of a message
    private readonly int _toAsk, _toAnswer; // seconds of silence, over HTTP/1.1
    private readonly int _window;   // of what is compressed for the client, or 0: messages are not compressed
    private bool _isCompressed;     // the message whose frames are coming
    private PooledBuffer? _text;    // the last one, out of its compression

    private struct Frame
    {
        public int Code, HeaderLength;
        public bool IsLast, IsCompressed;
        public int Length;
        public uint Mask;
    }

    internal WebSocketLink(PipeReader input, PipeWriter output, ReadOnlySequence<byte> received, ConnectionWatch? watch, StreamExchange? stream, int window, WebSocketAcceptContext context)
    {
        (_most, _toAsk, _toAnswer) = (context.MaxMessageSize, context.SecondsToAsk, context.SecondsToAnswer);
        _stream = stream;
        _window = window;
        _input = input;
        _output = output;
        _buffer = received;
        _watch = watch;
        if (watch is null)
            return;
        watch.ForMessage = _toAsk;
        watch.Waits(ConnectionWatch.For.Message);
    }

    // ---- The beginning --------------------------------------------------------------------------------------

    /// <summary>16 bytes in base64.</summary>
    internal static bool IsKey(ReadOnlySpan<byte> key) => key.Length == 24 && key[22] == '=' && key[23] == '=' && Base64.IsValid(key);

    internal static int WriteAccept(ReadOnlySpan<byte> key, Span<byte> into)
    {
        Span<byte> text = stackalloc byte[60];
        key.CopyTo(text);
        "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"u8.CopyTo(text[24..]);
        Span<byte> hash = stackalloc byte[SHA1.HashSizeInBytes];
        SHA1.HashData(text, hash);
        Base64.EncodeToUtf8(hash, into, out _, out int length);
        return length;
    }

    // ---- Reading --------------------------------------------------------------------------------------------

    /// <summary>The next message, if it has come.</summary>
    public bool TryRead(out MessageKind kind, out ReadOnlySpan<byte> message)
    {
        if (_fragmented == 0)
            Drop(mayServeAgain: true); // the last one was read
        if (_unsent >= MostUnflushed)
        {
            _isFull = true; // a message of a few bytes may be a megabyte once out of its compression, and so may its answer
            kind = default;
            message = default;
            return false;
        }

        if (TryReadUsual(out kind, out message))
            return true;
        while (!_isOver && TryReadHeader(out Frame frame))
        {
            if (frame.Code >= Close)
            {
                Control(frame);
                continue;
            }

            if (!_share.TryHold(Kept + frame.Length))
            {
                End(1013); // try again later
                break;
            }

            PooledBuffer whole = _message ??= new PooledBuffer();
            Take(frame, whole.GetSpan(frame.Length)[..frame.Length]);
            whole.Advance(frame.Length);
            if (frame.Code != 0)
            {
                _fragmented = frame.Code;
                _isCompressed = frame.IsCompressed;
            }

            if (!frame.IsLast)
                continue;
            kind = (MessageKind)_fragmented;
            _fragmented = 0;
            if (!_isCompressed)
                return Give(kind, message = whole.Written);
            if (!TryDecompress(whole))
                break;
            return Give(kind, message = _text!.Written);
        }

        kind = default;
        message = default;
        return false;
    }

    /// <summary>
    /// A message as nearly all are: in one frame, which was received in one piece. It is read where it is, its mask taken off there: the memory is that of who received it, and nobody looks at these bytes again.
    /// </summary>
    private bool TryReadUsual(out MessageKind kind, out ReadOnlySpan<byte> message)
    {
        kind = default;
        message = default;
        ReadOnlySpan<byte> come = _buffer.FirstSpan[_at..];
        if (come.Length < 6 || _isOver || _fragmented != 0)
            return false;
        int code = come[0] ^ 0x80, length = come[1] ^ 0x80, header = 6; // the last frame of its message, and masked
        if (length == 126 && come.Length >= 8)
        {
            length = BinaryPrimitives.ReadUInt16BigEndian(come[2..]);
            header = 8;
        }
        else if (length > 125)
        {
            return false;
        }

        if (code is not (1 or 2) || length > come.Length - header || length > _most)
            return false;
        Span<byte> text = MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(come), come.Length).Slice(header, length);
        Unmask(text, text, MemoryMarshal.Read<uint>(come[(header - 4)..]));
        _at += header + length;
        return Give(kind = (MessageKind)code, message = text);
    }

    private bool TryDecompress(PooledBuffer compressed)
    {
        PooledBuffer text = _text ??= new PooledBuffer();
        int code = MessageDeflate.Decompress(compressed.Written, text, _most, ref _share);
        if (code == 0)
            return true;
        text.Release();
        End(code);
        return false;
    }

    /// <summary>The bytes of the last message, or of the beginning of the next.</summary>
    private int Kept => (_message?.Length ?? 0) + (_text?.Length ?? 0);

    /// <summary>The last message was read. Of many small ones that came together, the next goes where it was: the memory is given back once they are all read.</summary>
    private void Drop(bool mayServeAgain = false)
    {
        if (_message is null)
            return;
        if (mayServeAgain && _message.Length <= Small && _text is null or { Length: 0 })
        {
            _message.Clear();
            return;
        }

        _message.Release();
        _text?.Release();
        _share.TryHold(0);
    }

    /// <summary>The connection is over, however it ended.</summary>
    public void Dispose()
    {
        Drop();
        _share.TryHold(0);
    }

    /// <summary>A client may say nothing for as long as it likes, but not leave the server with a large message that is not whole: that has to come at some speed, as a body does.</summary>
    private void WaitsForRest(bool isWaited)
    {
        if (_watch is not null)
        {
            if (isWaited && !_waitsForRest)
                _watch.BodyBegins();
            _watch.Waits(isWaited ? ConnectionWatch.For.RestOfMessage : ConnectionWatch.For.Message); // its silence begins here
        }
        else if (isWaited != _waitsForRest)
        {
            _stream?.WaitsForRestOfMessage(isWaited);
        }

        _waitsForRest = isWaited;
    }

    private bool Give(MessageKind kind, ReadOnlySpan<byte> message)
    {
        if (kind != MessageKind.Text || Utf8.IsValid(message))
            return true;
        End(1007);
        return false;
    }

    /// <summary>The header of the next frame, once the whole of it has come.</summary>
    private bool TryReadHeader(out Frame frame)
    {
        frame = default;
        ReadOnlySpan<byte> header = _buffer.FirstSpan[_at..];
        long available = header.Length;
        if (header.Length < MostHeader && !_buffer.IsSingleSegment)
        {
            _buffer = _buffer.Slice(_at);
            _at = 0;
            available = _buffer.Length;
            byte[] copy = new byte[Math.Min(available, MostHeader)];
            _buffer.Slice(0, copy.Length).CopyTo(copy);
            header = copy;
        }

        if (header.Length < 2)
            return false;
        int first = header[0], second = header[1], code = first & 0xF;
        bool isLast = (first & 0x80) != 0;
        // The first bit says that a message is compressed, if that was agreed on; no other extension is. And a client masks what it sends
        bool isCompressed = (first & 0x40) != 0;
        if ((first & 0x30) != 0 || (isCompressed && (_window == 0 || code is not (1 or 2))) || (second & 0x80) == 0 || code is (> 2 and < Close) or > Pong
            || (code >= Close && (!isLast || (second & 0x7F) > 125)) || (code is 1 or 2 && _fragmented != 0) || (code == 0 && _fragmented == 0))
        {
            End(1002);
            return false;
        }

        long length = second & 0x7F;
        int at = 2;
        if (length == 126)
        {
            if (header.Length < 4)
                return false;
            length = BinaryPrimitives.ReadUInt16BigEndian(header[2..]);
            at = 4;
        }
        else if (length == 127)
        {
            if (header.Length < 10)
                return false;
            length = BinaryPrimitives.ReadInt64BigEndian(header[2..]);
            at = 10;
        }

        if (length < 0 || length + (_message?.Length ?? 0) > _most)
        {
            End(length < 0 ? 1002 : 1009);
            return false;
        }

        if (header.Length < at + 4)
            return false;
        frame.Mask = MemoryMarshal.Read<uint>(header[at..]);
        frame.Code = code;
        frame.IsLast = isLast;
        frame.IsCompressed = isCompressed;
        frame.Length = (int)length;
        frame.HeaderLength = at + 4;
        if (available < frame.HeaderLength + length && !_buffer.IsSingleSegment)
            available = _buffer.Length - _at;
        return available >= frame.HeaderLength + length;
    }

    /// <summary>The bytes of a frame, out of their mask.</summary>
    private void Take(in Frame frame, Span<byte> into)
    {
        ReadOnlySpan<byte> first = _buffer.FirstSpan;
        int start = _at + frame.HeaderLength;
        if (first.Length - start >= frame.Length)
        {
            Unmask(first.Slice(start, frame.Length), into, frame.Mask);
            _at = start + frame.Length;
            return;
        }

        ReadOnlySequence<byte> all = _buffer.Slice(start, frame.Length);
        all.CopyTo(into);
        Unmask(into, into, frame.Mask);
        _buffer = _buffer.Slice(all.End);
        _at = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Unmask(ReadOnlySpan<byte> from, Span<byte> to, uint mask)
    {
        int i = 0;
        if (from.Length >= Vector<byte>.Count)
        {
            Vector<byte> wide = Vector.AsVectorByte(new Vector<uint>(mask));
            for (; i <= from.Length - Vector<byte>.Count; i += Vector<byte>.Count)
                (new Vector<byte>(from[i..]) ^ wide).CopyTo(to[i..]);
        }

        ulong twice = mask | ((ulong)mask << 32);
        for (; i <= from.Length - sizeof(ulong); i += sizeof(ulong))
            MemoryMarshal.Write(to[i..], MemoryMarshal.Read<ulong>(from[i..]) ^ twice);
        if ((from.Length & 4) != 0)
        {
            MemoryMarshal.Write(to[i..], MemoryMarshal.Read<uint>(from[i..]) ^ mask);
            i += 4;
        }

        if ((from.Length & 2) != 0)
        {
            MemoryMarshal.Write(to[i..], (ushort)(MemoryMarshal.Read<ushort>(from[i..]) ^ (ushort)mask));
            i += 2;
            mask >>= 16;
        }

        if ((from.Length & 1) != 0)
            to[i] = (byte)(from[i] ^ (byte)mask);
    }

    private void Control(in Frame frame)
    {
        Span<byte> payload = stackalloc byte[125];
        payload = payload[..frame.Length];
        Take(frame, payload);
        if (frame.Code == Ping)
        {
            Write(Pong, payload);
        }
        else if (frame.Code == Close)
        {
            int code = payload.Length >= 2 ? BinaryPrimitives.ReadUInt16BigEndian(payload) : 1000;
            bool isValid = payload.Length != 1 && code is (>= 1000 and <= 1003) or (>= 1007 and <= 1014) or (>= 3000 and <= 4999);
            End(!isValid ? 1002 : payload.Length > 2 && !Utf8.IsValid(payload[2..]) ? 1007 : code);
            if (_watch is not null)
                _watch.ClientStillSends = false; // this is what it ended with
        }
    }

    /// <summary>Tells the client why the connection ends: nothing is read nor written after it.</summary>
    private void End(int code)
    {
        if (_isOver)
            return;
        Span<byte> payload = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(payload, (ushort)code);
        Write(Close, payload);
        _isOver = true;
        if (_watch is not null)
            _watch.ClientStillSends = true;
    }

    // ---- Writing --------------------------------------------------------------------------------------------

    /// <summary>Writes a message. It leaves with the next <see cref="WaitAsync"/>.</summary>
    public void Write(MessageKind kind, ReadOnlySpan<byte> message)
    {
        if (_window == 0 || message.Length < MessageDeflate.Least || _isOver)
        {
            Write((int)kind, message);
            return;
        }

        var compressed = new PooledBuffer();
        if (MessageDeflate.TryCompress(message, _window, compressed))
            Write((int)kind | 0x40, compressed.Written);
        else
            Write((int)kind, message);
        compressed.Release();
    }

    private void Write(int code, ReadOnlySpan<byte> payload)
    {
        if (_isOver)
            return;
        bool inOne = payload.Length <= Small;
        Span<byte> span = _output.GetSpan(inOne ? payload.Length + 4 : 10);
        span[0] = (byte)(0x80 | code);
        int at;
        if (payload.Length < 126)
        {
            span[1] = (byte)payload.Length;
            at = 2;
        }
        else if (payload.Length <= ushort.MaxValue)
        {
            span[1] = 126;
            BinaryPrimitives.WriteUInt16BigEndian(span[2..], (ushort)payload.Length);
            at = 4;
        }
        else
        {
            span[1] = 127;
            BinaryPrimitives.WriteUInt64BigEndian(span[2..], (ulong)payload.Length);
            at = 10;
        }

        if (inOne)
        {
            payload.CopyTo(span[at..]);
            at += payload.Length;
        }

        _output.Advance(at);
        if (!inOne)
        {
            _output.Write(payload);
            at += payload.Length;
        }

        _unsent += at;
        _unflushed = true;
    }

    /// <summary>What was used of what came. What is left is the beginning of a frame, and is kept until the rest of it comes: it counts for that long.</summary>
    private void GiveBack(long left)
    {
        if (!_isOver && !_share.TryHold(Kept + left))
            End(1013); // try again later
        if (left == 0 || _isOver)
            _input.AdvanceTo(_buffer.End);
        else
            _input.AdvanceTo(_buffer.GetPosition(_at), _buffer.End);
    }

    /// <summary>Waits for more from the client, once what was written has left. False when the connection is over.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<bool> WaitAsync()
    {
        if (_fragmented == 0 || _isOver)
            Drop();
        long left = _buffer.Length - _at;
        bool goesOn = _isFull && !_isOver; // with what came already, once there is room
        _isFull = false;
        if (!goesOn)
            GiveBack(left);
        if (_isToldToStop || _watch is { IsStopping: true })
            End(1001); // the server goes away
        if (_unflushed)
        {
            _unflushed = false;
            int unsent = _unsent;
            _unsent = 0;
            ValueTask<FlushResult> flushing = _output.FlushAsync();
            bool waits = !flushing.IsCompleted;
            if (waits)
            {
                _watch?.WaitsForRoom(unsent);
                if (!_share.TryHold(Kept + left + unsent + HeldShare.OfKernel))
                    _watch?.Cut(CutReasons.NoMemory);
            }

            FlushResult flushed;
            try
            {
                flushed = await flushing.ConfigureAwait(false);
            }
            catch (Exception e) when (ClientGoneException.IsBehind(e))
            {
                throw new ClientGoneException("The client is gone.", e);
            }

            if (waits && _watch is not null)
            {
                _watch.Waits(ConnectionWatch.For.Message);
                _waitsForRest = false;
            }

            if (flushed.IsCompleted)
                return false;
        }

        if (_isOver)
            return false;
        if (goesOn)
            return true;
        _share.TryHold(Kept + left);
        WaitsForRest(Kept + left > HeldShare.Own);
        ReadResult read;
        try
        {
            read = await _input.ReadAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (ClientGoneException.IsBehind(e))
        {
            throw new ClientGoneException("The client is gone.", e);
        }

        _buffer = read.Buffer;
        if (_waitsForRest)
            _watch?.Received(_buffer.Length - left);
        _at = 0;
        _isToldToStop = _watch is null && read.IsCanceled;
        if (_buffer.Length > left)
        {
            _isAsked = false;
            _watch?.ForMessage = _toAsk;
            return true;
        }

        if (read.IsCompleted)
            return false;
        return !read.IsCanceled || _watch is null or { IsStopping: true } || Asks(); // one that is cancelled comes back here, with nothing to read
    }

    /// <summary>The client has said nothing for long: it is asked to, once. False: it was already.</summary>
    private bool Asks()
    {
        if (_isAsked)
        {
            _isOver = true;
            _watch!.Cut(CutReasons.NoAnswer);
            return false;
        }

        _isAsked = true;
        _watch!.ForMessage = _toAnswer;
        Write(Ping, default);
        return true;
    }
}
