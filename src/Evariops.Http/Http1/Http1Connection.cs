using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Text;
using Evariops.Http.Buffers;
using Evariops.Http.Hosting;
using Evariops.Http.Http2;
using Evariops.Http.Protocol;
using Evariops.Http.WebSockets;
using Evariops.IO.Rings.Network;

namespace Evariops.Http.Http1;

/// <summary>
/// A connection of HTTP/1.1, and its one request at a time. Requests that came together are served one after the other, and their responses
/// leave together.
/// </summary>
/// <param name="input">What the client sends.</param>
/// <param name="output">What it gets.</param>
/// <param name="router">What serves its requests.</param>
/// <param name="watch">The watch of the connection.</param>
/// <param name="mayBeHttp2">Whether the client may speak HTTP/2 from its first byte on: it is served so then.</param>
internal sealed class Http1Connection(PipeReader input, PipeWriter output, Router router, ConnectionWatch watch, bool mayBeHttp2 = false) : ExchangeCore
{
    private const int MostUnflushed = 32 * 1024;
    private const int LeastDropped = 256 * 1024; // of a body that nobody has read, however little a handler may read: another connection would cost more
    private const int WorthFilling = 4 * 1024;   // of a body, by the kernel: what is left of it costs the same either way
    private const int Ahead = 8;                 // times what has come of a body: the memory that its client gets for the rest of it

    private enum Stage : byte
    {
        Nothing,
        Whole,
        Started,
        StartedInChunks,
        Upgraded,
    }

    // What is of the connection, whatever its requests are
    private ReadOnlySequence<byte> _buffer; // received, and not used yet
    private bool _inputEnded;
    private long _scanned;                  // of the head that has not come whole
    private HeldShare _share;    // of a body that has not come whole, and of what the client does not take
    private long _copied;        // of a large response, or made for it, since what was written last left
    private bool _isCounted;     // it has its share already
    private bool _unflushed;
    private CancellationTokenSource? _givesUp; // the body that the kernel puts where it goes: made for the first of them
    private volatile bool _isGivenUp;          // the read of a handler that is done
    private bool _mayBeCancelled;              // by that, and for nothing: the read that was to end was over already
    private ValueTask<FlushResult>? _lent;     // memory of the application is on its way: nothing is written before that is over...
    private Unsent? _lentBody;                 // ... and this gives it back then
    private ReadOnlyMemory<byte>[] _pieces = [];

    /// <summary>The connection, when nothing stands between it and what is read and written here: TLS does.</summary>
    private readonly ITakesPieces? _taker = output is IWritesWhole ? null : watch.PiecesTo(output); // of large bodies, from where they are
    private readonly IRingConnection? _ring = watch.OnRing is { } ring && ReferenceEquals(ring.Output, output) ? ring : null;

    // What was answered before a handler that waits leaves meanwhile, by the thread that called it (FlushBeside). The handler may go on elsewhere at that very moment, and have something to write or to have leave: it leaves that
    // to the other, which does it before it goes on (TakesOver). Once that one is gone, all of it is the handler's
    private Lane? _lane;                       // where both meet: made when there is something of that kind for the first time, and most connections have none
    private Turns? _turns;                     // its requests, from the first of them on that left something there
    private bool _isShared;                    // there is, and the handler has not taken over
    private int _servedBy;                     // the thread that called it: there, one comes after the other
    private ValueTask<FlushResult>? _beside;   // it has not left yet

    private long _cameBefore;       // the requests that are served now (ConnectionWatch.CameBefore)
    private bool _hasServedOthers;  // than those of files, of what came by then: a client that sends them together has each see what those before it did

    private Head? _spareHead;    // for the next of the requests that came together: a connection that waits holds none

    /// <summary>What is of one request and of its response, beside what each version has of them: made anew as the next one begins (<see cref="BeginRequest"/>), as that is.</summary>
    private struct Turn
    {
        // The request
        public long Length;          // of its body, -1: not given
        public long BodyLeft;
        public bool IsChunked, IsCoded, AwaitsContinue, IsOld, HasWaitedForBody;
        public bool AsksToUpgrade;
        public bool KeepsAlive;
        public Chunks Chunks;
        public long Held;            // of the buffer, what the last read gave to the handler
        public long Given;           // of a body in chunks, piece by piece

        // The response
        public Stage Stage;
        public Exception? Failure;   // of its handler: the connection ends with it
        public long ToWrite;         // of a response whose length was told
        public WebSocketLink? Link;
    }

    private Turn _turn;

    // Memory that serves again, and is empty between two requests
    private PooledBuffer? _body; // out of its chunks, or put together
    private PooledBuffer? _fields, _trailers;

    /// <summary>Another request begins. Nothing of the one before is there any more, whatever its handler did: the next may be somebody else's, behind a proxy.</summary>
    private void BeginRequest()
    {
        BeginTurn();
        _turns?.Next();
        _turn = default;
        _turn.Length = -1;
        _turn.KeepsAlive = true;
        _body?.Release();
        _fields?.Release();
        _trailers?.Release();
    }

    internal override long? ContentLength => _turn.IsChunked ? null : _turn.Length < 0 ? 0 : _turn.Length;

    internal override bool HasStarted => _turn.Stage != Stage.Nothing;

    public async Task RunAsync()
    {
        try
        {
            while (true)
            {
                ValueTask<ReadResult> reading = input.ReadAsync();
                if (!reading.IsCompleted)
                {
                    GiveHeadBack();
                    watch.Waits(_buffer.IsEmpty ? ConnectionWatch.For.Request : ConnectionWatch.For.Head);
                }

                ReadResult read = await reading.ConfigureAwait(false);
                _buffer = read.Buffer;
                _inputEnded = read.IsCompleted;
                if (watch.CameBefore is var came && came != _cameBefore)
                    (_cameBefore, _hasServedOthers) = (came, false);
                if (read.IsCanceled && _buffer.IsEmpty)
                {
                    if (!_mayBeCancelled || watch.IsStopping)
                        return; // the server stops, or no request came for long. One that came at that very moment is served
                    _mayBeCancelled = false; // whoever wants the connection to end asks again
                }

                if (mayBeHttp2 && !_buffer.IsEmpty)
                {
                    bool? isHttp2 = Http2Connection.IsSpokenBy(_buffer);
                    if (isHttp2 == true)
                    {
                        input.AdvanceTo(_buffer.Start); // it reads them again
                        _buffer = default;
                        await new Http2Connection(input, output, router, watch).RunAsync().ConfigureAwait(false);
                        return;
                    }

                    mayBeHttp2 = isHttp2 is null; // the rest of it has to come
                }

                while (!mayBeHttp2 && !ServeUsual(out ValueTask served))
                {
                    if (!served.IsCompletedSuccessfully)
                    {
                        // Awaited here, where the connection has its state already, rather than in a method of its own, which would allocate one for each request that waits
                        if (_isShared && !served.IsCompleted)
                            FlushBeside();
                        try
                        {
                            await served.ConfigureAwait(false);
                        }
                        catch (Exception e) when (e is not RequestException)
                        {
                            if (IsReading)
                                await GiveReadUp().ConfigureAwait(false);
                            _turn.Failure = CauseOf(e);
                            if (_turn.Stage == Stage.Upgraded)
                                watch.Observer.Failed(_turn.Failure, null, watch.Client); // the request that began the WebSocket is forgotten
                            else
                                watch.Observer.Failed(_turn.Failure, this, Client);
                            watch.Told = e;
                            if (_turn.Stage != Stage.Nothing)
                                throw; // the client sees that its response is not whole
                            _turn.KeepsAlive = false;
                            _fields?.Release(); // they were of the response that did not come
                            Respond(500);
                        }
                    }
                    else
                    {
                        served.GetAwaiter().GetResult(); // what gives it may serve again once somebody has asked, and is not before (IValueTaskSource)
                    }

                    EndTurn();
                    if (IsReading)
                        await GiveReadUp().ConfigureAwait(false);
                    if (_turn.Stage == Stage.Upgraded)
                        return;
                    if (_turn.Stage == Stage.Whole && !_turn.IsChunked && _turn.BodyLeft == _turn.Held)
                        TakeHeld(); // the usual end
                    else
                        await End().ConfigureAwait(false);
                    ReturnHead();
                    if (!_turn.KeepsAlive)
                    {
                        watch.ClientStillSends = BodyIsLeft || !_buffer.IsEmpty;
                        await Flush().ConfigureAwait(false);
                        return;
                    }

                    // Many that came together: a client that does not read their responses is not to make us hold them all
                    if (!_buffer.IsEmpty && (_lent is not null || output.UnflushedBytes >= MostUnflushed) && !await Flush().ConfigureAwait(false))
                        return;
                }

                long begun = _buffer.Length; // of a head that has not come whole
                input.AdvanceTo(_buffer.Start, _buffer.End);
                if (_unflushed && !await Flush().ConfigureAwait(false))
                    return;
                if (!_share.TryHold(begun))
                    RequestException.Throw(503, "There is no memory left for a head that does not come whole.");
                if (_inputEnded || watch.IsStopping)
                    return;
            }
        }
        catch (RequestException e)
        {
            await Refuse(e).ConfigureAwait(false);
        }
        catch (Exception e) when (HttpEngine.IsEnd(e))
        {
        }
        finally
        {
            _turn.Link?.Dispose(); // if its handler did not
            EndTurn();
            if (_beside is not null || _lent is not null)
                await BeOver().ConfigureAwait(false);
            _share.TryHold(0);
            watch.Waits(ConnectionWatch.For.Nothing);
            if (_turn.Stage != Stage.Upgraded)
                ReturnHead();
            GiveHeadBack();
        }
    }

    /// <summary>
    /// A handler is done, and somebody still waits for the body that it had begun to read: that is told at once that it is over. Nothing else goes on before, for it has the connection, and the kernel may be writing into
    /// its memory. What the client still sends is then as what no handler has read (<see cref="End"/>).
    /// </summary>
    private async ValueTask GiveReadUp()
    {
        Task over = ReadOverAsync();
        _isGivenUp = true;
        GivesUp.Cancel();
        input.CancelPendingRead(); // whichever of the two it waits for, or is about to
        await over.ConfigureAwait(false);
        _isGivenUp = false;
        _givesUp = null;
        _mayBeCancelled = true;
    }

    /// <summary>
    /// Serves the requests that have come whole, as long as each is as most are: its handler is done at once, with a whole response, and the client stays. That is all that there is to do for them, and it is done here,
    /// where nothing is kept for what might wait.
    /// </summary>
    /// <param name="served">That of the last one, unless it is over like the others.</param>
    /// <returns>Whether there is none left. False: one was served, and the caller sees what becomes of it.</returns>
    private bool ServeUsual(out ValueTask served)
    {
        while (true)
        {
            served = default;
            if (_buffer.IsEmpty || !TryTakeHead())
                return true;
            watch.Waits(ConnectionWatch.For.Nothing); // what the handler waits for, it says
            if (_isShared = _unflushed || _beside is not null)
                (_lane, _servedBy) = (_lane ?? new Lane(), Environment.CurrentManagedThreadId);
            served = _isShared && _turn.AsksToUpgrade ? ServeAlone() : Serve();
            if (!served.IsCompletedSuccessfully || _turn.Stage != Stage.Whole || !_turn.KeepsAlive || BodyLeftUnread || IsReading || _lent is not null || output.UnflushedBytes >= MostUnflushed)
                return false;
            served.GetAwaiter().GetResult();
            EndTurn();
            TakeHeld();
            ReturnHead();
        }
    }

    /// <summary>Whether the client still sends a body that the handler has not read to its end, or was not given to it whole.</summary>
    private bool BodyLeftUnread => _turn.IsChunked ? !_turn.Chunks.IsOver || _turn.Given > 0 : _turn.BodyLeft != _turn.Held;

    /// <summary>What may become a WebSocket has the connection to itself: nothing of the requests that came before it is on its way any more.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask ServeAlone()
    {
        _isShared = false;
        if (!await Flush().ConfigureAwait(false))
            throw new ClientGoneException(Gone);
        await Serve().ConfigureAwait(false);
    }

    /// <summary>What a handler throws at once is told as what it throws later.</summary>
    private ValueTask Serve()
    {
        try
        {
            return watch.Serve(router, this);
        }
        catch (Exception e) when (e is not RequestException)
        {
            return ValueTask.FromException(e);
        }
    }

    /// <summary>The end of a response that was written in pieces, and of a body that was not read.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask End()
    {
        if (_turn.Stage == Stage.Nothing)
            Respond(StatusOfNothing);

        if (_turn.Stage == Stage.StartedInChunks && Verb != Verb.Head)
            WriteLastChunk();
        else if (_turn.Stage == Stage.Started && _turn.ToWrite > 0 && Verb != Verb.Head)
            _turn.KeepsAlive = false; // shorter than was told: the client sees it by the end of the connection
        if (_turn.AwaitsContinue && BodyIsLeft)
            _turn.KeepsAlive = false; // it was not told to send it
        if (_turn.KeepsAlive && BodyIsLeft)
            await DropBody().ConfigureAwait(false);

        if (_turn.KeepsAlive)
            await ReadAsync().ConfigureAwait(false); // gives the last piece back
        _body?.Release();
    }

    /// <summary>
    /// What nobody has read of a body is dropped as it comes, once the response has left, and the connection serves the next request. It costs no more than a body that a handler reads: it has to come at the same speed, and
    /// one that is much larger than a handler would get ends the connection.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask DropBody()
    {
        long most = Math.Max(MostOfBody, LeastDropped), dropped = 0;
        MaxRequestBodySize = null; // nobody is to be told that it is too large: there is a response already
        while (BodyIsLeft && _turn.KeepsAlive)
        {
            if (_turn.BodyLeft > most || dropped > most || watch.IsStopping)
                _turn.KeepsAlive = false;
            else
                dropped += (await ReadAsync().ConfigureAwait(false)).Length;
        }
    }

    private void WriteLastChunk()
    {
        if (_trailers is not { Length: > 0 } trailers)
        {
            Write("0\r\n\r\n"u8);
            return;
        }

        Write("0\r\n"u8);
        Write(trailers.Written);
        Write("\r\n"u8);
        trailers.Release();
    }

    internal override ConnectionWatch Watch => watch;

    private protected override CancellationToken Leaving => watch.ClientLeft;

    internal override long CameBefore => _hasServedOthers ? long.MaxValue : _cameBefore;

    internal override Version Version => _turn.IsOld ? HttpVersion.Version10 : HttpVersion.Version11;

    private bool BodyIsLeft => _turn.IsChunked ? !_turn.Chunks.IsOver : _turn.BodyLeft > 0;

    private void ReturnHead()
    {
        if (IsWatched)
        {
            watch.Observer.End(this, _turn.Failure);
            if (_turn.Stage != Stage.Upgraded) // whoever serves a WebSocket goes on
                EndTurn(); // for who was told
        }

        _hasServedOthers |= !IsOfFiles;
        Head?.Clear();
        (_spareHead, Head) = (Head ?? _spareHead, null!);
        _body?.Release();
        if (!_isCounted) // otherwise its response is still here: once that has left
            _share.TryHold(0);
    }

    private void GiveHeadBack()
    {
        _spareHead?.Return();
        _spareHead = null;
    }

    /// <summary>The memory of a body that comes in several pieces: what it takes, and not only what has come.</summary>
    private long OfBody => _body?.Capacity ?? 0;

    private void TakeHeld()
    {
        if (_turn.Held == 0)
            return;
        _buffer = _buffer.Slice(_turn.Held);
        _turn.BodyLeft -= _turn.Held;
        _turn.Held = 0;
    }

    // ---- The head of a request ------------------------------------------------------------------------------

    private bool TryTakeHead()
    {
        ReadOnlySpan<byte> first = _buffer.FirstSpan;
        if (_scanned == 0 && HeadScan.IsSupported && TryTakeUsualHead(first))
            return true;
        int end = first.IndexOf("\r\n\r\n"u8);
        int length;
        if (end > 0 && first[0] > ' ')
        {
            length = end + 4;
        }
        else
        {
            length = FindHead();
            if (length == 0)
                return false;
            first = _buffer.FirstSpan;
        }

        if (length > watch.Limits.MaxRequestHeadersTotalSize)
            RefuseLarge();
        Head head = Head = TakeSpareHead();
        head.Ensure(length);
        if (first.Length >= length)
            first[..length].CopyTo(head.Bytes);
        else
            _buffer.Slice(0, length).CopyTo(head.Bytes);
        head.Used = length;
        _buffer = _buffer.Slice(length);
        _scanned = 0;
        Parse(head.Bytes.AsSpan(0, length));
        return true;
    }

    private Head TakeSpareHead()
    {
        Head head = _spareHead ?? Head.Rent();
        _spareHead = null;
        return head;
    }

    /// <summary>
    /// Takes a head as nearly all are: whole, short, a path, this version of HTTP, and lines that are as they should. What it takes of one is what <see cref="Parse"/> would have, without a look for its end beforehand. That
    /// one tells of any other what is wrong, or that nothing is, or that the rest of it has to come.
    /// </summary>
    private bool TryTakeUsualHead(ReadOnlySpan<byte> first)
    {
        const int Most = Head.UsualSize - HeadScan.Behind; // what is behind a head is copied with it, for nothing
        int some = Math.Min(first.Length, Most);
        Head head = Head = TakeSpareHead();
        head.Ensure(some + HeadScan.Behind);
        first[..some].CopyTo(head.Bytes);
        head.Bytes[some] = 0; // no line has such a byte: one that is not whole ends here, whatever was there before
        BeginRequest();
        int length = ParseUsual(head.Bytes.AsSpan(0, some + HeadScan.Behind));
        if (length == 0 || length > watch.Limits.MaxRequestHeadersTotalSize)
        {
            head.Clear();
            (_spareHead, Head) = (head, null!);
            return false;
        }

        head.Used = length;
        _buffer = _buffer.Slice(length);
        return true;
    }

    /// <summary>
    /// The length of a head that is not whole in the first segment, or 0: more has to come. What can already be told to be no request is refused
    /// at once, rather than when its client gives up.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int FindHead()
    {
        // An empty line or two before a request are ignored (RFC 9112, 2.2)
        Span<byte> two = stackalloc byte[2];
        for (int skipped = 0; ; skipped++)
        {
            ReadOnlySpan<byte> start = _buffer.FirstSpan;
            if (_buffer.IsEmpty || start[0] is not ((byte)'\r'))
                break;
            if (_buffer.Length < 2)
                return 0;
            _buffer.Slice(0, 2).CopyTo(two);
            if (two[1] != '\n' || skipped == 4)
                RequestException.Throw(400, "This is no request.");
            _buffer = _buffer.Slice(2);
        }

        if (_buffer.IsEmpty)
            return 0;
        int limit = watch.Limits.MaxRequestHeadersTotalSize, most = (int)Math.Min(_buffer.Length, limit + 4);
        byte[] rented = Arrays.Shared.Rent(most);
        try
        {
            Span<byte> text = rented.AsSpan(0, most);
            _buffer.Slice(0, most).CopyTo(text);
            int from = (int)Math.Max(0, Math.Min(_scanned, most) - 3);
            int end = text[from..].IndexOf("\r\n\r\n"u8);
            if (end >= 0)
                return from + end + 4;
            CheckFirstLine(text);
            if (most > limit)
                RequestException.Throw(431, "The head of the request is too large.");
            for (int at = from; text[at..].IndexOf((byte)'\n') is >= 0 and var found; at += found + 1)
            {
                if (at + found == 0 || text[at + found - 1] != '\r')
                    RequestException.Throw(400, "A line ends without CR.");
            }

            _scanned = most;
            return 0;
        }
        finally
        {
            Arrays.Shared.Return(rented);
        }
    }

    /// <summary>Refuses what can be no request by its first line, or by what there is of it: too long a method is not known, and too long a target is told so (RFC 9112, 3).</summary>
    private void CheckFirstLine(ReadOnlySpan<byte> text)
    {
        int line = text.IndexOf((byte)'\r');
        ReadOnlySpan<byte> request = line < 0 ? text : text[..line];
        int method = request.IndexOf((byte)' ');
        if (!Grammar.IsToken(method < 0 ? request : request[..method]) || method == 0)
            RequestException.Throw(400, "This is no request.");
        if (request.Length <= watch.Limits.MaxRequestLineSize + 64)
            return;
        RequestException.Throw(method < 0 || method > 64 ? 501 : 414, "The first line of the request is too long.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RefuseLarge()
    {
        CheckFirstLine(_buffer.Slice(0, watch.Limits.MaxRequestHeadersTotalSize).ToArray());
        RequestException.Throw(431, "The head of the request is too large.");
    }

    /// <summary>The length of the head that <paramref name="text"/> begins with, or 0: it is not as most are. It ends by <see cref="HeadScan.Behind"/> bytes that were not received, the first of which is 0.</summary>
    private int ParseUsual(ReadOnlySpan<byte> text)
    {
        var scan = new HeadScan(text);
        int target;
        if (text.StartsWith("GET "u8))
        {
            Verb = Verb.Get;
            target = 4;
        }
        else if (text.StartsWith("POST "u8))
        {
            Verb = Verb.Post;
            target = 5;
        }
        else
        {
            target = scan.EndOfName(0) + 1;
            if (target == 1 || text[target - 1] != ' ')
                return 0;
            SetVerb(text[..(target - 1)]);
        }

        if (text[target] != '/')
            return 0;
        HeadScan.Target(text.Slice(target, HeadScan.Behind), out int length, out int path, out bool isNormal);
        if (length == HeadScan.Behind || !text[(target + length)..].StartsWith(" HTTP/1.1\r\n"u8) || length > watch.Limits.MaxRequestLineSize)
            return 0;
        if (!isNormal)
            return 0; // its normal form goes behind the head, whose end is not known here
        SetNormalTarget(target, length, path);

        int hosts = 0;
        for (int at = target + length + 11; ;)
        {
            int colon = scan.EndOfName(at);
            if (text[colon] != ':')
            {
                if (colon != at || text[at] != '\r' || text[at + 1] != '\n' || hosts != 1)
                    return 0;
                TakeBody();
                return at + 2;
            }

            int value = colon + 1, end = scan.EndOfValue(value), valueEnd = end;
            if (colon == at || text[end] != '\r' || text[end + 1] != '\n')
                return 0;
            while (value < valueEnd && text[value] is (byte)' ' or (byte)'\t')
                value++;
            while (valueEnd > value && text[valueEnd - 1] is (byte)' ' or (byte)'\t')
                valueEnd--;
            Head.Add(at, colon - at, value, valueEnd - value);
            if (colon - at is 4 or 6 or 10 or 14 or 17)
                Known(text[at..colon], text[value..valueEnd], ref hosts);
            at = end + 2;
        }
    }

    private void Parse(ReadOnlySpan<byte> text)
    {
        BeginRequest();

        int line = text.IndexOf((byte)'\r');
        ReadOnlySpan<byte> request = text[..line];
        int target = TakeVerb(request);
        int targetEnd = request[target..].IndexOf((byte)' ');
        if (targetEnd <= 0)
            RequestException.Throw(400, "The request line is not valid.");
        targetEnd += target;
        ReadOnlySpan<byte> version = request[(targetEnd + 1)..];
        if (!version.SequenceEqual("HTTP/1.1"u8))
            OldVersion(version);
        TakeTarget(request[target..targetEnd], target);

        int hosts = 0;
        for (int at = line + 2; at < text.Length - 2;)
        {
            ReadOnlySpan<byte> rest = text[at..];
            int end = rest.IndexOf((byte)'\r');
            ReadOnlySpan<byte> field = rest[..end];
            if (text[at - 1] != '\n' || rest[end + 1] != '\n')
                RequestException.Throw(400, "A line ends without LF.");
            int colon = field.IndexOf((byte)':');
            if (colon <= 0 || !Grammar.IsToken(field[..colon]) || !Grammar.IsValue(field[(colon + 1)..]))
                RequestException.Throw(400, "A header field is not valid.");
            int value = colon + 1, valueEnd = end;
            while (value < valueEnd && field[value] is (byte)' ' or (byte)'\t')
                value++;
            while (valueEnd > value && field[valueEnd - 1] is (byte)' ' or (byte)'\t')
                valueEnd--;
            Head.Add(at, colon, at + value, valueEnd - value);
            if (colon is 4 or 6 or 10 or 14 or 17)
                Known(field[..colon], field[value..valueEnd], ref hosts);
            at += end + 2;
        }

        if (hosts != 1 && !(_turn.IsOld && hosts == 0))
            RequestException.Throw(400, "A request names one host.");
        TakeBody();
    }

    /// <summary>What the fields of a head say of the body behind it.</summary>
    private void TakeBody()
    {
        if (_turn.IsChunked)
        {
            if (_turn.Length >= 0 || _turn.IsOld)
                RequestException.Throw(400, "The length of the body is told twice.");
            if (_turn.IsCoded)
                RequestException.Throw(501, "The body has a coding that is not known.");
            _turn.Chunks = default;
        }
        else if (_turn.IsCoded)
        {
            RequestException.Throw(400, "Nobody can tell where the body ends.");
        }
        else if (_turn.Length > 0)
        {
            _turn.BodyLeft = _turn.Length;
        }
    }

    private int TakeVerb(ReadOnlySpan<byte> request)
    {
        if (request.StartsWith("GET "u8))
        {
            Verb = Verb.Get;
            return 4;
        }

        if (request.StartsWith("POST "u8))
        {
            Verb = Verb.Post;
            return 5;
        }

        int end = request.IndexOf((byte)' ');
        if (end <= 0 || !Grammar.IsToken(request[..end]))
            RequestException.Throw(400, "The request line is not valid.");
        SetVerb(request[..end]);
        return end + 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void OldVersion(ReadOnlySpan<byte> version)
    {
        if (version.SequenceEqual("HTTP/1.0"u8))
        {
            _turn.IsOld = true;
            _turn.KeepsAlive = false;
            return;
        }

        if (version.Length == 8 && version.StartsWith("HTTP/"u8) && char.IsAsciiDigit((char)version[5]) && version[6] == '.' && char.IsAsciiDigit((char)version[7]))
        {
            if (version[5] == '1')
                return; // a later one of HTTP/1: served as the last that is known (RFC 9110, 2.5)
            RequestException.Throw(505, "This version of HTTP is not served.");
        }

        RequestException.Throw(400, "The request line is not valid.");
    }

    private void TakeTarget(ReadOnlySpan<byte> target, int at)
    {
        if (target.Length > watch.Limits.MaxRequestLineSize)
            RequestException.Throw(414, "The target is too long.");
        if (!Grammar.IsTarget(target))
            RequestException.Throw(400, "The target is not valid.");
        if (target[0] != '/')
        {
            if (Verb == Verb.Options && target.Length == 1 && target[0] == '*')
            {
                SetTarget(at, 1);
                return;
            }

            if (Verb == Verb.Connect)
                RequestException.Throw(501, "This server is no proxy.");
            int scheme = Ascii.EqualsIgnoreCase(target[..Math.Min(7, target.Length)], "http://"u8) ? 7 : Ascii.EqualsIgnoreCase(target[..Math.Min(8, target.Length)], "https://"u8) ? 8 : 0;
            if (scheme == 0)
                RequestException.Throw(400, "The target is not valid.");
            int end = target[scheme..].IndexOfAny((byte)'/', (byte)'?');
            ReadOnlySpan<byte> authority = end < 0 ? target[scheme..] : target.Slice(scheme, end);
            if (authority.IsEmpty || !Grammar.IsAuthority(authority))
                RequestException.Throw(400, "The target is not valid.");
            SetAuthority(at + scheme, authority.Length); // rather than that of Host (RFC 9112, 3.2.2)
            if (end < 0 || target[scheme + end] == '?')
            {
                // No path: it is that of the root. The byte before is no more read
                int from = end < 0 ? target.Length : scheme + end;
                PutPath(target[from..]);
                return;
            }

            at += scheme + end;
            target = target[(scheme + end)..];
        }

        SetTarget(at, target.Length);
    }

    /// <summary>The path that the target has not, and its query, behind the head: the bytes before are those of the authority.</summary>
    private void PutPath(ReadOnlySpan<byte> query)
    {
        Head head = Head;
        int at = head.Used, length = query.Length + 1;
        byte[] path = [(byte)'/', .. query];
        head.Ensure(at + length);
        path.CopyTo(head.Bytes, at);
        head.Used = at + length;
        SetTarget(at, length);
    }

    private void Known(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value, ref int hosts)
    {
        switch (name.Length)
        {
            case 4 when (BinaryPrimitives.ReadUInt32LittleEndian(name) | 0x20202020) == 0x74736F68: // host
                hosts++;
                if (!HeadScan.IsUsualAuthority(value) && !Grammar.IsAuthority(value))
                    RequestException.Throw(400, "The host is not valid.");
                break;
            case 6 when Ascii.EqualsIgnoreCase(name, "expect"u8):
                if (!Ascii.EqualsIgnoreCase(value, "100-continue"u8))
                    RequestException.Throw(417, "This expectation is not met.");
                _turn.AwaitsContinue = !_turn.IsOld;
                break;
            case 10 when Ascii.EqualsIgnoreCase(name, "connection"u8):
                if (!Ascii.EqualsIgnoreCase(value, "keep-alive"u8)) // as most say that say something
                    TakeConnection(value);
                else if (_turn.IsOld)
                    _turn.KeepsAlive = true;
                break;
            case 14 when Ascii.EqualsIgnoreCase(name, "content-length"u8):
                if (_turn.Length >= 0 || !Grammar.TryParseLength(value, out _turn.Length))
                    RequestException.Throw(400, "The length of the body is not valid.");
                break;
            case 17 when Ascii.EqualsIgnoreCase(name, "transfer-encoding"u8):
                if (_turn.IsChunked)
                    RequestException.Throw(400, "Something was done to the chunks.");
                if (Ascii.EqualsIgnoreCase(value, "chunked"u8))
                    _turn.IsChunked = true;
                else
                    TakeCodings(value);
                break;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TakeConnection(ReadOnlySpan<byte> value)
    {
        if (Grammar.Has(value, "close"u8))
            _turn.KeepsAlive = false;
        else if (_turn.IsOld && Grammar.Has(value, "keep-alive"u8))
            _turn.KeepsAlive = true;
        _turn.AsksToUpgrade |= Grammar.Has(value, "upgrade"u8);
    }

    /// <summary>Codings of the body that this server does not know. Chunks have to be the last, once: they tell where it ends, and nothing else does (RFC 9112, 6.3).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TakeCodings(ReadOnlySpan<byte> value)
    {
        int last = value.LastIndexOf((byte)',');
        ReadOnlySpan<byte> before = last < 0 ? default : Grammar.Trim(value[..last]);
        _turn.IsCoded = true;
        _turn.IsChunked = !before.IsEmpty && !Grammar.Has(before, "chunked"u8) && Ascii.EqualsIgnoreCase(Grammar.Trim(value[(last + 1)..]), "chunked"u8);
    }

    // ---- The body of a request ------------------------------------------------------------------------------

    internal override ValueTask<ReadOnlyMemory<byte>> ReadWholeAsync(int most)
    {
        if (_turn.IsChunked)
            return ReadWholeChunked(most);
        TakeHeld();
        if (_turn.BodyLeft > most)
            RequestException.ThrowTooLarge(most);
        if (_buffer.FirstSpan.Length < _turn.BodyLeft)
            return ReadWholeSlowly();
        _turn.Held = _turn.BodyLeft; // it is in one piece where it was received, as most are
        return new ValueTask<ReadOnlyMemory<byte>>(_buffer.First[..(int)_turn.Held]);
    }

    /// <summary>Puts together what comes in several pieces. Each leaves what it was received in: there are never two of a large body.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ReadOnlyMemory<byte>> ReadWholeSlowly()
    {
        PooledBuffer whole = _body ??= new PooledBuffer();
        while (true)
        {
            if (!_buffer.IsEmpty)
            {
                ReadOnlySequence<byte> come = _buffer.Slice(0, Math.Min(_buffer.Length, _turn.BodyLeft));
                if (whole.Free < come.Length)
                    MakeRoom(whole, (int)come.Length);
                whole.Write(come);
                _turn.BodyLeft -= come.Length;
                _buffer = _buffer.Slice(come.End);
            }

            if (_turn.BodyLeft == 0)
                return whole.WrittenMemory;
            if (_ring is not null && _turn.BodyLeft >= WorthFilling && whole.Free < WorthFilling)
                MakeRoom(whole, 0);
            int length = (int)Math.Min(whole.Free, _turn.BodyLeft);
            await (_ring is not null && length >= WorthFilling ? Fill(whole, length) : ReadMore()).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Room for what comes of a body, of which there are <paramref name="more"/> bytes: for all of it, if its client has sent some part of it already. One that only says how large it is gets a few times what it sent,
    /// that counts as if it had come; and once there is little memory, no more than what came.
    /// </summary>
    private void MakeRoom(PooledBuffer whole, int more)
    {
        long come = whole.Length + more, wanted = Math.Min(whole.Length + _turn.BodyLeft, come * Ahead);
        if (!_share.TryHold(wanted))
            wanted = come;
        if (wanted > whole.Length)
            whole.GetSpan((int)(wanted - whole.Length));
    }

    /// <summary>What cancels the reads that have the kernel put a body where it goes.</summary>
    private CancellationTokenSource GivesUp => Volatile.Read(ref _givesUp) ?? Interlocked.CompareExchange(ref _givesUp, new CancellationTokenSource(), null) ?? _givesUp;

    /// <summary>Has the kernel put the next bytes of a body behind those that are there: nobody copies them.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask Fill(PooledBuffer whole, int length)
    {
        await AskForBody().ConfigureAwait(false);
        HoldBody(0);
        input.AdvanceTo(_buffer.Start, _buffer.End);
        _buffer = default;
        int come;
        _body = null; // as long as the kernel writes there, it is nobody's: whatever becomes of the connection, it does not go to another request
        try
        {
            ValueTask<int> filling = _ring!.ReadIntoAsync(whole.GetMemory()[..length], GivesUp.Token);
            if (!filling.IsCompleted)
            {
                WaitsForBody();
                watch.WaitsForFill();
            }

            come = await filling.ConfigureAwait(false);
        }
        catch (Exception e) when (ClientGoneException.IsBehind(e))
        {
            throw new ClientGoneException(_isGivenUp ? Over : Gone, e);
        }
        finally
        {
            _body = whole; // it writes there no more
            watch.Waits(ConnectionWatch.For.Nothing);
        }

        whole.Advance(come);
        _turn.BodyLeft -= come;
        watch.Received(come);
        if (_isGivenUp)
            throw new ClientGoneException(Over);
        if (come == length)
            return;
        _turn.KeepsAlive = false;
        throw new ClientGoneException(Short);
    }

    private ValueTask<ReadOnlyMemory<byte>> ReadWholeChunked(int most)
    {
        _body ??= new PooledBuffer();
        if (_turn.Given > 0)
            _body.Clear(); // the last piece, by which some of the body was read already
        Unchunk(most + 1L - _body.Length);
        if (!_turn.Chunks.IsOver)
            return ReadWholeChunkedSlowly(most);
        if (_body.Length > most)
            RequestException.ThrowTooLarge(most);
        return new ValueTask<ReadOnlyMemory<byte>>(_body.WrittenMemory);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ReadOnlyMemory<byte>> ReadWholeChunkedSlowly(int most)
    {
        while (true)
        {
            if (_body!.Length > most)
                RequestException.ThrowTooLarge(most);
            if (_turn.Chunks.IsOver)
                return _body.WrittenMemory;
            await ReadMore().ConfigureAwait(false);
            Unchunk(most + 1L - _body.Length);
        }
    }

    private void Unchunk(long room)
    {
        while (!_buffer.IsEmpty && !_turn.Chunks.IsOver)
        {
            ReadOnlySpan<byte> piece = _buffer.FirstSpan;
            int before = _body!.Length;
            int used = _turn.Chunks.Read(piece, _body, room);
            room -= _body.Length - before;
            _buffer = _buffer.Slice(used);
            if (used < piece.Length)
                break; // no more room, or over
        }

        if (_turn.Chunks.IsOver && _turn.Chunks.Trailers is { Length: > 0 } trailers)
            TakeTrailers(trailers);
    }

    private void TakeTrailers(PooledBuffer lines)
    {
        Head head = Head;
        int start = head.Used, length = lines.Length;
        head.Ensure(start + length);
        lines.Written.CopyTo(head.Bytes.AsSpan(start));
        head.Used = start + length;
        lines.Release();
        for (int at = start; at < start + length;)
        {
            ReadOnlySpan<byte> line = head.Bytes.AsSpan(at, start + length - at);
            line = line[..line.IndexOf((byte)'\n')];
            int colon = line.IndexOf((byte)':');
            ReadOnlySpan<byte> value = line[(colon + 1)..];
            int spaces = value.IndexOfAnyExcept((byte)' ', (byte)'\t');
            head.AddTrailer(at, colon, at + colon + 1 + Math.Max(spaces, 0), Grammar.Trim(value).Length);
            at += line.Length + 1;
        }
    }

    internal override ValueTask<ReadOnlyMemory<byte>> ReadAsync()
    {
        const int Piece = 64 * 1024;
        if (_turn.IsChunked)
        {
            _body ??= new PooledBuffer();
            _body.Clear();
            Unchunk(Piece);
            if (_body.Length > 0 && (_turn.Given += _body.Length) > MostOfBody)
                RequestException.ThrowTooLarge(MostOfBody);
            return _body.Length > 0 || _turn.Chunks.IsOver ? new ValueTask<ReadOnlyMemory<byte>>(_body.WrittenMemory) : ReadSlowly();
        }

        TakeHeld();
        if (_turn.BodyLeft == 0)
            return default;
        if (_turn.Length > MostOfBody)
            RequestException.ThrowTooLarge(MostOfBody);
        if (_buffer.IsEmpty)
            return ReadSlowly();
        ReadOnlyMemory<byte> piece = default;
        foreach (ReadOnlyMemory<byte> one in _buffer) // a piece is what was received in one
        {
            piece = one;
            if (!one.IsEmpty)
                break;
        }

        _turn.Held = Math.Min(piece.Length, _turn.BodyLeft);
        return new ValueTask<ReadOnlyMemory<byte>>(piece[..(int)_turn.Held]);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ReadOnlyMemory<byte>> ReadSlowly()
    {
        await ReadMore().ConfigureAwait(false);
        return await ReadAsync().ConfigureAwait(false);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask ReadMore()
    {
        await AskForBody().ConfigureAwait(false);
        long had = _buffer.Length;
        HoldBody(had);
        input.AdvanceTo(_buffer.Start, _buffer.End);
        _buffer = default;
        ReadResult read;
        try
        {
            ValueTask<ReadResult> reading = input.ReadAsync();
            if (reading.IsCompleted)
            {
                read = await reading.ConfigureAwait(false);
            }
            else
            {
                WaitsForBody();
                watch.Waits(ConnectionWatch.For.Body);
                read = await reading.ConfigureAwait(false);
                watch.Waits(ConnectionWatch.For.Nothing); // from here on, the handler takes the time it likes
            }
        }
        catch (Exception e) when (ClientGoneException.IsBehind(e))
        {
            throw new ClientGoneException(Gone, e);
        }

        _buffer = read.Buffer;
        watch.Received(_buffer.Length - had);
        if (_isGivenUp)
            throw new ClientGoneException(Over);
        if (read.IsCompleted && _buffer.Length <= had) // one that is cancelled, by a stop that came just before this request, reads again
        {
            _turn.KeepsAlive = false;
            throw new ClientGoneException(Short);
        }
    }

    private const string Gone = "The client is gone.", Short = "The body ended before its end.", Over = "The request is over.";

    /// <summary>Before more of a body is waited for: a client that waits to be told sends it from now on, and has all that there is for it.</summary>
    private ValueTask AskForBody() => TakesOver() ? AskForBodyNow() : Later(AskForBodyNow);

    private ValueTask AskForBodyNow()
    {
        if (_turn.AwaitsContinue && _turn.Stage == Stage.Nothing)
        {
            _turn.AwaitsContinue = false;
            Write("HTTP/1.1 100 Continue\r\n\r\n"u8);
        }

        return FlushAllNow();
    }

    /// <summary>What there is of a body is held until the rest has come, with so many bytes <paramref name="beside"/> it.</summary>
    private void HoldBody(long beside)
    {
        if (!_share.TryHold(beside + OfBody))
            RequestException.Throw(503, "There is no memory left for a body that does not come whole.");
    }

    private void WaitsForBody()
    {
        if (!_turn.HasWaitedForBody)
            watch.BodyBegins();
        _turn.HasWaitedForBody = true;
    }

    // ---- The response ---------------------------------------------------------------------------------------

    private protected override void WriteField(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value) => WriteField(_fields ??= new PooledBuffer(), name, value);

    internal override void WriteTrailer(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        if (_turn.Stage == Stage.StartedInChunks)
            WriteField(_trailers ??= new PooledBuffer(), name, value);
    }

    internal override ValueTask FlushAsync() => TakesOver() ? FlushAllNow() : Later(FlushAllNow);

    private ValueTask FlushAllNow() => _unflushed ? FlushOrThrow() : default;

    private static void WriteField(PooledBuffer fields, ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        int length = name.Length + value.Length + 4;
        Span<byte> span = fields.GetSpan(length)[..length];
        name.CopyTo(span);
        ": "u8.CopyTo(span[name.Length..]);
        value.CopyTo(span[(name.Length + 2)..]);
        "\r\n"u8.CopyTo(span[^2..]);
        fields.Advance(length);
    }

    /// <summary>
    /// What is written is the handler's from here on, until it is done. False: another thread has what was answered before leave at this very moment. Whatever the handler does then is left to that one (<see cref="Later"/> and
    /// those after it), which does it in its order, and before it goes on with the connection: nothing of it is still to come once the request is over.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TakesOver()
    {
        if (!_isShared)
            return true;
        if (Environment.CurrentManagedThreadId != _servedBy)
            return TakesOverElsewhere();
        _isShared = false;
        return true;
    }

    private bool TakesOverElsewhere()
    {
        if (!_lane!.TryEnter(out Lane.Turn turn)) // or something that this handler has left is not done yet
            return false;
        using (turn)
            _isShared = false;
        return true;
    }

    private Lane.Entry EnterAsync() => _lane!.EnterAsync(new Claim(_turns ??= new Turns()));

    /// <summary>Has something begun in the place of the handler, which goes on elsewhere once that is over.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask Later(Func<ValueTask> does)
    {
        try
        {
            ValueTask begun;
            using (await EnterAsync())
                begun = does();
            await begun.ConfigureAwait(false);
        }
        finally
        {
            await _lane!.OutAsync();
        }
    }

    internal override void Respond(ReadOnlySpan<byte> contentType, ReadOnlySpan<byte> body)
    {
        Check(contentType, !body.IsEmpty, _turn.Stage != Stage.Nothing);
        if (TakesOver())
        {
            RespondNow(contentType, body);
            return;
        }

        Unsent copy = s_bodies.Take();
        copy.Write(body);
        RespondLater(contentType, copy);
    }

    private void RespondLater(ReadOnlySpan<byte> contentType, Unsent body)
    {
        _turn.Stage = Stage.Whole; // it is said, whenever it is written
        _ = RespondLater(contentType.ToArray(), body);
    }

    private async Task RespondLater(byte[] contentType, Unsent body)
    {
        using (await EnterAsync())
        {
            try
            {
                if (body.IsOne && body.Length < WorthKeeping)
                    RespondNow(contentType, body.Whole);
                else
                    RespondPiecesNow(contentType, body);
            }
            catch (Exception e)
            {
                Break(e);
            }
        }

        body.GiveUp();
        s_bodies.Give(body);
    }

    /// <summary>Something has failed that is nobody's doing but ours, and nobody is there to hear of it.</summary>
    private void Break(Exception error)
    {
        watch.Observer.Tell(error, null, watch.Client);
        watch.Abort(CutReasons.NoWay);
    }

    private void RespondNow(ReadOnlySpan<byte> contentType, ReadOnlySpan<byte> body)
    {
        if (Verb != Verb.Head && !MayKeep(body.Length))
        {
            RespondNoRoom();
            return;
        }

        Announce(watch);
        bool inOne = body.Length <= 16 * 1024 && Verb != Verb.Head;
        Span<byte> span = output.GetSpan(MostHead + contentType.Length + (_fields?.Length ?? 0) + (inOne ? body.Length : 0));
        int at = WriteHead(span, contentType, body.Length);
        if (inOne)
        {
            body.CopyTo(span[at..]);
            at += body.Length;
        }

        output.Advance(at);
        if (!inOne && Verb != Verb.Head)
            WriteLarge(body);
        _turn.Stage = Stage.Whole;
        _unflushed = true;
    }

    /// <summary>There is no memory left for the response to wait in.</summary>
    private void RespondNoRoom()
    {
        _fields?.Release();
        Status = 503;
        _turn.KeepsAlive = false; // nor for others that this client would ask for: another takes its place
        RespondNow(default, default);
    }

    internal override int WorthKeeping => _taker?.Worth ?? int.MaxValue;

    private protected override void RespondPieces(ReadOnlySpan<byte> contentType, Unsent body)
    {
        Check(contentType, hasBody: true, _turn.Stage != Stage.Nothing);
        if (TakesOver())
        {
            RespondPiecesNow(contentType, body);
            return;
        }

        Unsent given = s_bodies.Take();
        body.MoveTo(given);
        RespondLater(contentType, given);
    }

    private void RespondPiecesNow(ReadOnlySpan<byte> contentType, Unsent body)
    {
        bool lends = body.Length >= WorthKeeping && Verb != Verb.Head && (_beside is null || TookBeside()); // else its client does not take what came before
        if (Verb != Verb.Head && !MayKeep(lends ? body.Held : body.Length))
        {
            body.GiveUp();
            RespondNoRoom();
            return;
        }

        WriteHead(contentType, body.Length);
        _turn.Stage = Stage.Whole;
        _unflushed = true;
        if (lends)
        {
            // It goes from where it is, with its head and with what else was written before. What the server has made is in its memory until then
            _copied += body.Held;
            body.MoveTo(_lentBody ??= new Unsent());
            _lent = _taker!.SendAsync(_lentBody.ShowAll(ref _pieces));
            return;
        }

        foreach (ReadOnlyMemory<byte> piece in Verb == Verb.Head ? default : body.ShowAll(ref _pieces))
            WriteLarge(piece.Span);
        body.GiveUp();
        Array.Clear(_pieces);
    }

    /// <summary>What was lent is the server's again.</summary>
    private void TakeBack()
    {
        if (_lentBody is not { Length: > 0 })
            return;
        _lentBody.GiveUp();
        Array.Clear(_pieces);
    }

    private const int MostHead = 320;

    /// <summary>The head of a response whose body comes behind it.</summary>
    private void WriteHead(ReadOnlySpan<byte> contentType, long length)
    {
        Announce(watch);
        Span<byte> span = output.GetSpan(MostHead + contentType.Length + (_fields?.Length ?? 0));
        output.Advance(WriteHead(span, contentType, length));
    }

    /// <summary>The head of a response. A length of -1: it comes in chunks, or lasts as long as the connection for a client that knows none.</summary>
    private int WriteHead(Span<byte> span, ReadOnlySpan<byte> contentType, long length)
    {
        Clock.Stamp now = Clock.Now;
        int at;
        Log?.Sends(contentType, Status is 204 or 304 ? -1 : length);
        if (Status == 200)
        {
            now.Ok.CopyTo(span);
            at = now.Ok.Length;
        }
        else
        {
            at = Put(span, 0, "HTTP/1.1 "u8);
            Utf8Formatter.TryFormat(Status, span[at..], out int digits);
            at += digits;
            span[at++] = (byte)' ';
            at = Put(span, at, Reasons.Of(Status));
            at = Put(span, at, "\r\nDate: "u8);
            at = Put(span, at, now.Date);
            at = Put(span, at, "\r\n"u8);
        }

        if (!contentType.IsEmpty)
        {
            at = Put(span, at, "Content-Type: "u8);
            at = Put(span, at, contentType);
            at = Put(span, at, "\r\n"u8);
        }

        if (_fields is { Length: > 0 } fields)
        {
            at = Put(span, at, fields.Written);
            fields.Release();
        }

        if (length >= 0)
        {
            if (Status is not (204 or 304))
            {
                at = Put(span, at, "Content-Length: "u8);
                Utf8Formatter.TryFormat(length, span[at..], out int digits);
                at += digits;
                at = Put(span, at, "\r\n"u8);
            }
        }
        else if (_turn.IsOld)
        {
            _turn.KeepsAlive = false;
        }
        else
        {
            at = Put(span, at, "Transfer-Encoding: chunked\r\n"u8);
        }

        if (!_turn.KeepsAlive || watch.IsStopping)
        {
            _turn.KeepsAlive = false;
            at = Put(span, at, "Connection: close\r\n"u8);
        }
        else if (_turn.IsOld)
        {
            at = Put(span, at, "Connection: keep-alive\r\n"u8);
        }

        return Put(span, at, "\r\n"u8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Put(Span<byte> span, int at, ReadOnlySpan<byte> text)
    {
        text.CopyTo(span[at..]);
        return at + text.Length;
    }

    /// <summary>
    /// Whether there is room for so much of a response until its client takes it. This is asked before it is written: a connection that is cut holds what it was given until its transport has done with it.
    /// A small one is counted if it waits (<see cref="FlushSlowly"/>): most do not.
    /// </summary>
    private bool MayKeep(long bytes)
    {
        const int Small = 64 * 1024;
        if (bytes <= Small)
            return true;
        return _share.TryHold(OfBody + _copied + bytes + HeldShare.OfKernel) && (_isCounted = true); // so much is there to be counted if it waits
    }

    private void WriteLarge(ReadOnlySpan<byte> bytes)
    {
        if (output is IWritesWhole whole)
            whole.WriteWhole(bytes);
        else
            output.Write(bytes);
        _copied += bytes.Length;
    }

    private void Write(ReadOnlySpan<byte> bytes)
    {
        output.Write(bytes);
        _unflushed = true;
    }

    internal override void Start(ReadOnlySpan<byte> contentType, long length)
    {
        Check(contentType, hasBody: false, _turn.Stage != Stage.Nothing);
        if (HasNoBody)
            length = 0;
        _turn.ToWrite = length;
        _turn.Stage = length < 0 && !_turn.IsOld ? Stage.StartedInChunks : Stage.Started;
        if (TakesOver())
            StartNow(contentType, length);
        else
            _ = StartLater(contentType.ToArray(), length);
    }

    private async Task StartLater(byte[] contentType, long length)
    {
        using (await EnterAsync())
        {
            try
            {
                StartNow(contentType, length);
            }
            catch (Exception e)
            {
                Break(e);
            }
        }
    }

    private void StartNow(ReadOnlySpan<byte> contentType, long length)
    {
        WriteHead(contentType, length);
        _unflushed = true;
    }

    internal override ValueTask WriteAsync(BodyPiece piece)
    {
        CheckPiece(_turn.Stage is Stage.Started or Stage.StartedInChunks);
        if (piece.Length == 0 || Verb == Verb.Head)
        {
            piece.GiveBack();
            return default;
        }

        if (!TakesOver())
            return WriteLater(piece);
        if (BeginPiece(piece.Length) is { } why)
        {
            piece.GiveBack();
            throw why;
        }

        foreach (ReadOnlySpan<byte> one in piece)
            WriteSome(one);
        piece.GiveBack();
        return EndPiece();
    }

    private ValueTask WriteLater(BodyPiece piece)
    {
        Unsent copy = s_bodies.Take();
        piece.AddTo(copy); // of which nothing is kept once this returns
        return WriteLater(copy);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask WriteLater(Unsent piece)
    {
        try
        {
            ValueTask leaves;
            using (await EnterAsync())
            {
                if (BeginPiece(piece.Length) is { } why)
                    throw why;
                foreach (ReadOnlyMemory<byte> one in piece.ShowAll(ref _pieces))
                    WriteSome(one.Span);
                Array.Clear(_pieces);
                leaves = EndPiece();
            }

            await leaves.ConfigureAwait(false);
        }
        finally
        {
            piece.GiveUp();
            s_bodies.Give(piece);
            await _lane!.OutAsync();
        }
    }

    /// <summary>What comes before so many bytes of a body. Why there is none, if there is not to be.</summary>
    private Exception? BeginPiece(long length)
    {
        if (!MayKeep(length))
        {
            watch.Cut(CutReasons.NoMemory);
            return new ClientGoneException(CutReasons.NoMemory);
        }

        if (_turn.Stage == Stage.StartedInChunks)
        {
            Span<byte> size = output.GetSpan(20);
            Utf8Formatter.TryFormat(length, size, out int digits, 'X');
            "\r\n"u8.CopyTo(size[digits..]);
            output.Advance(digits + 2);
        }
        else if (_turn.ToWrite >= 0 && (_turn.ToWrite -= length) < 0)
        {
            return new InvalidOperationException("The response is longer than was told.");
        }

        return null;
    }

    private void WriteSome(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 4096)
            WriteLarge(bytes);
        else
            output.Write(bytes);
    }

    private ValueTask EndPiece()
    {
        if (_turn.Stage == Stage.StartedInChunks)
            output.Write("\r\n"u8);
        _unflushed = true;
        return output.UnflushedBytes < 32 * 1024 ? default : FlushOrThrow();
    }

    [SupportedOSPlatformGuard("linux")]
    internal override bool TakesFiles => _ring is not null && watch.IsServedByRing;

    [SupportedOSPlatform("linux")]
    internal override ValueTask<int> WriteFileAsync(RingFileSource file, long offset, long count) => TakesOver() ? WriteFileNow(file, offset, count) : WriteFileLater(file, offset, count);

    [SupportedOSPlatform("linux")]
    private async ValueTask<int> WriteFileLater(RingFileSource file, long offset, long count)
    {
        try
        {
            ValueTask<int> leaves;
            using (await EnterAsync())
                leaves = WriteFileNow(file, offset, count);
            return await leaves.ConfigureAwait(false);
        }
        finally
        {
            await _lane!.OutAsync();
        }
    }

    [SupportedOSPlatform("linux")]
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<int> WriteFileNow(RingFileSource file, long offset, long count)
    {
        // Nothing of it is in our memory, or 64 KB at the most, once a disk has brought them: that is not counted. But a client that takes nothing is given a minute, for each piece
        const int Longest = 128 * 1024;
        Debug.Assert(_turn.Stage == Stage.Started && count <= _turn.ToWrite && Verb != Verb.Head);
        int length;
        try
        {
            length = await file.WriteAsync(_ring!, offset, count, Longest).ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            return 0;
        }

        _turn.ToWrite -= length;
        _unflushed = true;
        await FlushOrThrow().ConfigureAwait(false);
        return length;
    }

    private ValueTask FlushOrThrow()
    {
        ValueTask<bool> leaves = Flush();
        if (!leaves.IsCompletedSuccessfully)
            return WaitOrThrow(leaves);
        return leaves.Result ? default : ValueTask.FromException(new ClientGoneException(Gone));
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask WaitOrThrow(ValueTask<bool> leaves)
    {
        if (!await leaves.ConfigureAwait(false))
            throw new ClientGoneException(Gone);
    }

    /// <summary>False once the client is gone.</summary>
    private ValueTask<bool> Flush()
    {
        if (_beside is not { } beside || TookBeside())
            return FlushNow();
        _beside = null;
        return FlushBehind(beside);
    }

    /// <summary>What was answered before a handler that waits is not to wait for it. Once that one has taken over, it goes with what the handler has to say. What the handler leaves meanwhile is done as this ends.</summary>
    private void FlushBeside()
    {
        if (!_lane!.TryEnter(out Lane.Turn turn))
            return; // the handler does so at this very moment
        using (turn)
        {
            if (!_isShared || !_unflushed || (_beside is not null && !TookBeside()))
                return;
            _unflushed = false;
            _beside = output.FlushAsync();
            TookBeside();
        }
    }

    /// <summary>Whether what left so is over. If not, whoever is the next to have something leave waits for it.</summary>
    private bool TookBeside()
    {
        if (!_beside!.Value.IsCompletedSuccessfully)
            return false;
        _ = _beside.Value.Result; // that the client is gone, the next one is told too
        _beside = null;
        return true;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> FlushBehind(ValueTask<FlushResult> beside) => await FlushSlowly(beside, 0, 0).ConfigureAwait(false) && await Flush().ConfigureAwait(false);

    /// <summary>
    /// The connection ends while something of it is still on its way, for a handler has failed, or the client has asked for something that there is not. That is over before whoever has the transport next says anything there,
    /// as the last word of TLS: it has one thing sent at a time. A client that takes none of it is waited for as any.
    /// </summary>
    private async ValueTask BeOver()
    {
        try
        {
            if (_beside is { } beside)
                await FlushSlowly(beside, 0, 0).ConfigureAwait(false);
            if (_lent is { } lent)
                await FlushSlowly(lent, _copied, _lentBody!.Length).ConfigureAwait(false);
        }
        catch (ClientGoneException)
        {
        }

        _beside = _lent = null;
    }

    private ValueTask<bool> FlushNow()
    {
        _unflushed = false;
        long copied = _copied;
        _copied = 0;
        ValueTask<FlushResult> flushing = _lent ?? output.FlushAsync();
        long lent = _lent is null ? 0 : _lentBody!.Length;
        _lent = null;
        if (!flushing.IsCompletedSuccessfully)
            return FlushSlowly(flushing, copied, lent);
        TakeBack();
        if (_isCounted)
            Uncount();
        return new ValueTask<bool>(!flushing.Result.IsCompleted);
    }

    /// <summary>What was written has left. A body that came whole is there as long as its request.</summary>
    private void Uncount()
    {
        _isCounted = false;
        _share.TryHold(OfBody);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> FlushSlowly(ValueTask<FlushResult> flushing, long copied, long lent)
    {
        int ofKernel = HeldShare.OfKernelWith(lent);
        watch.WaitsForRoom(copied, isKernelCounted: ofKernel > 0);
        if (!_share.TryHold(OfBody + copied + ofKernel))
            watch.Cut(CutReasons.NoMemory);
        try
        {
            return !(await flushing.ConfigureAwait(false)).IsCompleted;
        }
        catch (Exception e) when (ClientGoneException.IsBehind(e))
        {
            throw new ClientGoneException(Gone, e);
        }
        finally
        {
            TakeBack(); // however it ended, nobody reads it any more
            Uncount();
            watch.HasRoom();
        }
    }

    /// <summary>What is no request, or cannot be served: the client is told, and the connection ends.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask Refuse(RequestException refused)
    {
        if (IsReading)
            await GiveReadUp().ConfigureAwait(false);
        _turn.KeepsAlive = false;
        watch.ClientStillSends = true;
        if (_turn.Stage == Stage.Upgraded || (_turn.Stage != Stage.Nothing && Head is not null))
            return; // this request has its response, or the beginning of it: another would be taken for that of the next
        if (Head is null) // what came is no request, and has nothing of the one before
        {
            Head = Head.Rent();
            BeginRequest();
            _turn.KeepsAlive = false;
        }

        _fields?.Release();
        if (Verb == Verb.Head && refused.Detail is null)
            Verb = Verb.Get;
        RespondTo(refused);
        await Flush().ConfigureAwait(false);
    }

    // ---- WebSockets -----------------------------------------------------------------------------------------

    internal override bool IsWebSocket => _turn.AsksToUpgrade && Verb == Verb.Get && !_turn.IsOld && TryGetHeader("upgrade"u8, out ReadOnlySpan<byte> upgrade) && Grammar.Has(upgrade, "websocket"u8);

    private protected override WebSocketLink Open(WebSocketAcceptContext context)
    {
        if (!IsWebSocket)
            throw RequestException.OfWebSocket(_turn.IsOld ? 400 : 426, RequestException.NoWebSocket);
        if (!TryGetHeader("sec-websocket-version"u8, out ReadOnlySpan<byte> version) || !version.SequenceEqual("13"u8))
            throw RequestException.OfWebSocket(426, RequestException.NoSuchWebSocket);
        if (!TryGetHeader("sec-websocket-key"u8, out ReadOnlySpan<byte> key) || !WebSocketLink.IsKey(key))
            throw RequestException.OfWebSocket(400, "The header 'sec-websocket-key' has to be 16 bytes in base64.");
        if (_turn.IsChunked || _turn.Length > 0)
            throw RequestException.OfWebSocket(400, "A request for a WebSocket has no body.");

        int window = context.DangerousEnableCompression ? MessageDeflate.Negotiate(this) : 0;
        Span<byte> span = output.GetSpan(192 + 32 + MessageDeflate.MostAnswer);
        int at = Put(span, 0, "HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Accept: "u8);
        at += WebSocketLink.WriteAccept(key, span[at..]);
        if (window != 0)
        {
            at = Put(span, at, "\r\nSec-WebSocket-Extensions: "u8);
            at += MessageDeflate.WriteAnswer(span[at..], window);
        }

        output.Advance(Put(span, at, "\r\n\r\n"u8));
        _turn.Stage = Stage.Upgraded;
        Status = 101;
        ReturnHead(); // a connection of WebSockets lasts: it holds nothing of the request that began it
        GiveHeadBack();
        return _turn.Link = new WebSocketLink(input, output, _buffer, watch, stream: null, window, context);
    }
}
