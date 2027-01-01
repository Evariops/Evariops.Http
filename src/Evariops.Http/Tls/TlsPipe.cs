using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Evariops.Http.Buffers;
using Evariops.Http.Protocol;

namespace Evariops.Http.Tls;

/// <summary>
/// TLS between a connection of TCP and what serves it: the handshake, then the records (RFC 9846, 5). They are opened from where the transport received
/// them, and made where it sends them from. All that is written between two flushes leaves in as few records as can be.
/// </summary>
/// <remarks>
/// What reads and what writes may be two threads: each has its own keys, and the first tells the second what it has to say. What writes goes by a lane, for nobody to use a key that is gone, nor two threads the same at once: that
/// of the connection above, if it has one (<see cref="IHasLane"/>).
/// </remarks>
internal sealed class TlsPipe : IDuplexPipe, IHandshakeCarrier
{
    private const int MostSent = 16 * 1024 - RecordKeys.Overhead; // of text in a record: what it makes has 16 KB, and not some bytes more, for which pools give twice that
    private const int MostSilent = 32;                       // records in a row that say nothing to the reader
    private const int ForEarly = 64 * 1024, LeastEarly = 1024; // bytes sent before the handshake that are skipped, and what a record counts for at least

    private readonly IDuplexPipe _transport;
    private readonly long _mostRecords;
    private readonly TlsCryptography _cryptography;
    private ServerHandshake? _handshake; // until it is over

    // What reads
    private RecordKeys? _theirs, _theirNext;
    private bool _isEnded;   // the client says nothing more, or what it says is not listened to
    private int _silent;
    private int _early = ForEarly;
    private int _ofUpdate;   // the bytes that came of a KeyUpdate which is not whole

    // What writes
    private readonly Lane _lane = new();
    private RecordKeys? _ours;
    private volatile bool _isOver; // a handler may still write then
    private bool _isDisguised;

    // What the first tells the second
    private TlsAlert? _lastWord = TlsAlert.CloseNotify; // none, when the client ended by an error of its own
    private volatile bool _isBroken;                    // nothing is said any more but that
    private volatile bool _owesUpdate;

    private TlsRefusal? _refusal; // of the handshake

    private TlsPipe(IDuplexPipe transport, TlsOffer offer, long mostRecords)
    {
        _transport = transport;
        _mostRecords = mostRecords;
        _cryptography = offer.Cryptography;
        _handshake = new ServerHandshake(offer, this);
        Input = new Reader(this);
        Output = new Writer(this);
    }

    public PipeReader Input { get; }

    public PipeWriter Output { get; }

    /// <summary>The protocol above that the client and the server agreed on, or nothing.</summary>
    public byte[] Protocol { get; private set; } = [];

    // ---- The beginning and the end --------------------------------------------------------------------------

    /// <summary>Null when the client and the server do not agree, or when the client leaves.</summary>
    /// <param name="transport">The bytes of the connection.</param>
    /// <param name="offer">What the client may agree on.</param>
    /// <param name="mostRecords">The records that the server makes with a key before it takes the next.</param>
    /// <param name="refused">Told why there is none, when it is not that the client has left.</param>
    public static async Task<TlsPipe?> AcceptAsync(IDuplexPipe transport, TlsOffer offer, long mostRecords = RecordKeys.MostRecords, Action<TlsRefusal>? refused = null)
    {
        var pipe = new TlsPipe(transport, offer, mostRecords);
        bool isAgreed = false;
        try
        {
            isAgreed = await pipe.ShakeAsync().ConfigureAwait(false);
            return isAgreed ? pipe : null;
        }
        finally
        {
            if (!isAgreed)
            {
                pipe.Free(); // however it ended
                if (pipe._refusal is { } refusal)
                    refused?.Invoke(refusal); // the client may have left on its last word, and what is still sent to it fails
            }
        }
    }

    private async Task<bool> ShakeAsync()
    {
        while (true)
        {
            ReadResult read = await _transport.Input.ReadAsync().ConfigureAwait(false);
            if (read.IsCanceled || (read.IsCompleted && read.Buffer.IsEmpty))
                return false;
            try
            {
                Take(read);
            }
            catch (CryptographicException)
            {
                (_lastWord, _isBroken) = (TlsAlert.InternalError, true); // of the server's own doing, and its host is told
                throw;
            }
            finally
            {
                if (_isBroken)
                    SayLastWord();
                if (_isBroken || _handshake is not null || ((Reader)Input).Text.Length == 0) // else, what the client is given to go on with leaves with the response
                    await _transport.Output.FlushAsync().ConfigureAwait(false);
            }

            if (_isBroken)
                return false;
            if (_handshake is null)
                return true;
            if (_isEnded)
                return false;
        }
    }

    /// <summary>Tells the client that nothing more comes, or why, and ends.</summary>
    public async ValueTask EndAsync()
    {
        using (await _lane.ComeInAsync())
        {
            if (_isOver)
                return;
            _isOver = true;
            SayLastWord();
        }

        try
        {
            await _transport.Output.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            Free();
        }
    }

    private void SayLastWord()
    {
        const byte Warning = 1, Fatal = 2;
        if (_lastWord is not { } word)
            return;
        ReadOnlySpan<byte> alert = [word == TlsAlert.CloseNotify ? Warning : Fatal, (byte)word];
        if (_ours is null)
            SendClear(RecordType.Alert, alert);
        else
            Send(RecordType.Alert, alert);
    }

    private void Free()
    {
        _isOver = true;
        _lane.Do(static p =>
        {
            p._ours?.Dispose();
            ((Writer)p.Output).Release();
        }, this);
        _theirs?.Dispose();
        _theirNext?.Dispose();
        _handshake?.Dispose();
        ((Reader)Input).Release();
    }

    // ---- What the handshake says and gives --------------------------------------------------------------------

    void IHandshakeCarrier.Send(TlsLevel level, ReadOnlySpan<byte> messages)
    {
        for (int length; !messages.IsEmpty; messages = messages[length..])
        {
            length = Math.Min(messages.Length, RecordKeys.MostText);
            if (level == TlsLevel.Hello)
                SendClear(RecordType.Handshake, messages[..length]);
            else
                Send(RecordType.Handshake, messages[..length]);
        }

        if (level == TlsLevel.Hello && _handshake!.WantsDisguise && !_isDisguised)
        {
            _isDisguised = true;
            SendClear(RecordType.ChangeCipherSpec, [1]); // it says nothing, for what lies between and knows TLS 1.2 alone (RFC 9846, E.4)
        }
    }

    void IHandshakeCarrier.Enter(TlsLevel level, ReadOnlySpan<byte> clientSecret, ReadOnlySpan<byte> serverSecret)
    {
        _ours?.Dispose();
        _ours = new RecordKeys(_cryptography, serverSecret);
        if (level == TlsLevel.Handshake)
            _theirs = new RecordKeys(_cryptography, clientSecret);
        else
            _theirNext = new RecordKeys(_cryptography, clientSecret); // once it has finished
    }

    // ---- What the client says -----------------------------------------------------------------------------------

    /// <summary>Takes the records that came whole: what they say to the reader is added to its text. False when that is nothing.</summary>
    private bool Take(in ReadResult read)
    {
        PooledBuffer text = ((Reader)Input).Text;
        int had = text.Length;
        ReadOnlySequence<byte> rest = read.Buffer;
        try
        {
            while (!_isEnded && TryCut(ref rest, text))
            {
            }
        }
        catch (TlsException e)
        {
            _lastWord = e.Alert;
            _isBroken = _isEnded = true;
            if (_handshake is not null)
                _refusal = TlsRefusal.Of(e);
        }

        _transport.Input.AdvanceTo(rest.Start, read.Buffer.End);
        _isEnded |= read.IsCompleted;
        if (text.Length == 0)
            text.Release(); // a connection that waits for its client holds nothing
        return text.Length > had;
    }

    /// <summary>Takes the next record, if it came whole.</summary>
    private bool TryCut(ref ReadOnlySequence<byte> rest, PooledBuffer into)
    {
        ReadOnlySpan<byte> first = rest.FirstSpan;
        Span<byte> header = stackalloc byte[RecordKeys.Header];
        int length = RecordKeys.Header;
        if (first.Length >= RecordKeys.Header)
        {
            length += LengthOf(first);
        }
        else
        {
            if (rest.Length < RecordKeys.Header)
                return false;
            rest.Slice(0, RecordKeys.Header).CopyTo(header);
            length += LengthOf(header);
        }

        if (first.Length >= length)
        {
            Take(first[..length], into);
        }
        else
        {
            if (rest.Length < length)
                return false;
            rest.Slice(0, RecordKeys.Header).CopyTo(header);
            if (header[0] == RecordType.Application && _theirs is not null)
            {
                // It lies in several pieces: what it holds is put together where its text goes, and opened there
                Span<byte> held = into.GetSpan(length - RecordKeys.Header)[..(length - RecordKeys.Header)];
                rest.Slice(RecordKeys.Header, held.Length).CopyTo(held);
                Open(header, held, into);
                rest = rest.Slice(length);
                return true;
            }

            byte[] whole = Arrays.Shared.Rent(length);
            try
            {
                rest.Slice(0, length).CopyTo(whole);
                Take(whole.AsSpan(0, length), into);
            }
            finally
            {
                Arrays.Shared.Return(whole);
            }
        }

        rest = rest.Slice(length);
        return true;
    }

    /// <summary>What a record holds, by its header: one that is none is known by it.</summary>
    private static int LengthOf(ReadOnlySpan<byte> header)
    {
        int length = (header[3] << 8) | header[4];
        if (header[0] is < RecordType.ChangeCipherSpec or > RecordType.Application)
            throw Unexpected();
        if (length > (header[0] == RecordType.Application ? RecordKeys.MostProtected : RecordKeys.MostText))
            throw new TlsException(TlsAlert.RecordOverflow, "A record is too long.");
        return length;
    }

    private static TlsException Unexpected() => new(TlsAlert.UnexpectedMessage, "A record is not in its place.");

    /// <summary>Whether a message of the handshake has begun and is not whole: nothing else may come before its end.</summary>
    private bool IsInside => _handshake?.IsInside ?? _ofUpdate > 0;

    private void Take(ReadOnlySpan<byte> record, PooledBuffer into)
    {
        byte type = record[0];
        if (type != RecordType.Application)
        {
            TakeClear(type, record[RecordKeys.Header..]);
            return;
        }

        if (_theirs is null)
        {
            if (!IsEarly(record.Length))
                throw Unexpected();
            return;
        }

        Open(record[..RecordKeys.Header], record[RecordKeys.Header..], into);
    }

    /// <summary>Takes a record that is protected. What it holds may lie already where the next text goes.</summary>
    private void Open(ReadOnlySpan<byte> header, ReadOnlySpan<byte> held, PooledBuffer into)
    {
        Span<byte> text = into.GetSpan(held.Length);
        int length;
        byte type;
        try
        {
            length = _theirs!.Open(header, held, text, out type);
        }
        catch (TlsException e) when (e.Alert == TlsAlert.BadRecordMac && IsEarly(RecordKeys.Header + held.Length))
        {
            return;
        }

        _early = 0;
        text = text[..length];
        if (IsInside && type != RecordType.Handshake)
            throw Unexpected();
        switch (type)
        {
            case RecordType.Application when _handshake is null:
                into.Advance(length);
                if (length > 0)
                    _silent = 0;
                else
                    SaysNothing();
                break;
            case RecordType.Handshake when length > 0:
                if (_handshake is null)
                    TakeUpdate(text);
                else
                    TakeFinish(text);
                break;
            case RecordType.Alert:
                TakeAlert(text);
                break;
            default:
                throw Unexpected();
        }
    }

    /// <summary>What is not protected: the hellos, what only looks like TLS 1.2, and the alert of a client that has no keys.</summary>
    private void TakeClear(byte type, ReadOnlySpan<byte> text)
    {
        if (_handshake is null || (type != RecordType.Handshake && IsInside))
            throw Unexpected();
        switch (type)
        {
            case RecordType.Handshake when !text.IsEmpty && _handshake.Level == TlsLevel.Hello:
                _handshake.Receive(TlsLevel.Hello, text);
                break;
            case RecordType.ChangeCipherSpec when text is [1] && _handshake.HasBegun:
                SaysNothing();
                break;
            case RecordType.Alert:
                TakeAlert(text);
                break;
            default:
                throw Unexpected();
        }
    }

    /// <summary>
    /// What a client sends before the handshake that would let it, for it has a session of another server's in mind (RFC 9846, 4.3.10). The server said that it
    /// does not take it, and it is known by its keys: they are none that the server has.
    /// </summary>
    private bool IsEarly(int length)
    {
        if (_handshake is not { HasEarlyData: true, IsInside: false } || _early <= 0)
            return false;
        _early -= Math.Max(length, LeastEarly); // each costs an attempt to open it
        return true;
    }

    private void TakeFinish(ReadOnlySpan<byte> text)
    {
        _handshake!.Receive(TlsLevel.Handshake, text);
        if (!_handshake.IsOver)
            return;
        _theirs!.Dispose();
        (_theirs, _theirNext) = (_theirNext, null);
        Protocol = _handshake.Protocol;
        _handshake.Dispose();
        _handshake = null;
        _silent = 0;
    }

    /// <summary>The client goes on with its next key, and may want the server to do the same (RFC 9846, 4.7.3). It has nothing else to say of the handshake.</summary>
    private void TakeUpdate(ReadOnlySpan<byte> text)
    {
        ReadOnlySpan<byte> start = [HandshakeType.KeyUpdate, 0, 0, 1];
        for (; _ofUpdate < start.Length; _ofUpdate++, text = text[1..])
        {
            if (text.IsEmpty)
                return;
            if (text[0] != start[_ofUpdate])
                throw _ofUpdate == 0 ? Unexpected() : new TlsException(TlsAlert.DecodeError, "The update of a key is not of the length that it has.");
        }

        if (text.IsEmpty)
            return;
        if (text[0] > 1)
            throw new TlsException(TlsAlert.IllegalParameter, "The client neither asks for a new key of the server nor does not.");
        if (text.Length > 1)
            throw Unexpected(); // it goes on under a key that it has not begun to use
        _ofUpdate = 0;
        _theirs!.Update();
        if (text[0] == 1)
            _owesUpdate = true; // before what the server says next, and once however many times it is asked
        SaysNothing();
    }

    private void TakeAlert(ReadOnlySpan<byte> text)
    {
        if (text.IsEmpty)
            throw Unexpected();
        if (text.Length != 2)
            throw new TlsException(TlsAlert.DecodeError, "An alert is not of the length that it has.");
        switch ((TlsAlert)text[1])
        {
            case TlsAlert.UserCanceled: // the end comes behind it
                SaysNothing();
                break;
            case TlsAlert.CloseNotify: // the server may go on
                _isEnded = true;
                break;
            default:
                _lastWord = null;
                _isBroken = _isEnded = true;
                if (_handshake is not null)
                    _refusal = TlsRefusal.ByClient(text[1]);
                break;
        }
    }

    /// <summary>A record that is right, and costs the server more than its client: there may be some, and not only that.</summary>
    private void SaysNothing()
    {
        if (++_silent > MostSilent)
            throw new TlsException(TlsAlert.UnexpectedMessage, "The client has nothing to say, and does not stop.");
    }

    // ---- What the server says ---------------------------------------------------------------------------------

    /// <summary>A record of its own, in one piece, that the kernel takes as it is.</summary>
    private void Send(byte type, ReadOnlySpan<byte> text, ReadOnlySpan<byte> end = default)
    {
        int length = text.Length + end.Length + RecordKeys.Overhead;
        _ours!.Seal(type, text, end, _transport.Output.GetSpan(length)[..length]);
        _transport.Output.Advance(length);
    }

    private void SendClear(byte type, ReadOnlySpan<byte> text)
    {
        ReadOnlySpan<byte> header = [type, 3, 3, (byte)(text.Length >> 8), (byte)text.Length];
        _transport.Output.Write(header);
        _transport.Output.Write(text);
    }

    /// <summary>Takes the turn of who writes. False: the connection is over, or about to be.</summary>
    private bool TryWrite(out Lane.Turn turn)
    {
        if (_lane.TryEnter(out turn))
            return true;
        return _isOver ? false : throw new InvalidOperationException("Two threads write to a connection at once.");
    }

    /// <summary>Nothing of it leaves once the connection is broken or over: a flush says so.</summary>
    private void Encrypt(ReadOnlySpan<byte> text)
    {
        if (!TryWrite(out Lane.Turn turn))
            return;
        using (turn)
        {
            for (int length; !text.IsEmpty && !_isBroken && !_isOver; text = text[length..])
            {
                KeepKey();
                length = Math.Min(text.Length, MostSent);
                Send(RecordType.Application, text[..length]);
            }
        }
    }

    /// <summary>The same for what is in a buffer of ours, that nobody else reads meanwhile.</summary>
    private void Encrypt(PooledBuffer ours)
    {
        Span<byte> text = ours.WrittenAndMore;
        if (!TryWrite(out Lane.Turn turn))
            return;
        using (turn)
        {
            for (int left = ours.Length, length; left > 0 && !_isBroken && !_isOver; left -= length, text = text[length..])
            {
                KeepKey();
                length = Math.Min(left, MostSent);
                if (length == text.Length)
                {
                    Send(RecordType.Application, text); // there is nothing behind it
                    return;
                }

                Span<byte> record = _transport.Output.GetSpan(length + RecordKeys.Overhead)[..(length + RecordKeys.Overhead)];
                _ours!.SealOurs(RecordType.Application, text[..(length + 1)], record);
                _transport.Output.Advance(record.Length);
            }
        }
    }

    private const int WorthApart = 4 * 1024; // of a text: less is copied to what comes before or behind it

    /// <summary>
    /// The same for a text that lies in pieces. A large one is made records of from where it is, and the little that is behind it goes with it, as the head of the next frame. The others are put together, and so
    /// are all of them when the cryptography wants its text in one piece.
    /// </summary>
    private void Encrypt(ReadOnlySpan<ReadOnlyMemory<byte>> pieces)
    {
        ReadOnlySpan<byte> piece = default;
        Span<byte> end = stackalloc byte[RecordKeys.MostEnd];
        long left = 0;
        foreach (ReadOnlyMemory<byte> one in pieces)
            left += one.Length;
        if (!TryWrite(out Lane.Turn turn))
            return;
        using (turn)
        {
            for (int next = 0; !_isBroken && !_isOver;)
            {
                while (piece.IsEmpty)
                {
                    if (next == pieces.Length)
                        return;
                    piece = pieces[next++].Span;
                }

                KeepKey();
                int length = 0;
                if (_ours!.TakesTwo && piece.Length >= WorthApart)
                {
                    ReadOnlySpan<byte> text = piece[..Math.Min(piece.Length, MostSent)];
                    piece = piece[text.Length..];
                    for (int room = Math.Min(end.Length, MostSent - text.Length); piece.IsEmpty && next < pieces.Length && pieces[next].Length <= room - length; next++)
                    {
                        pieces[next].Span.CopyTo(end[length..]);
                        length += pieces[next].Length;
                    }

                    Send(RecordType.Application, text, end[..length]);
                    left -= text.Length + length;
                    continue;
                }

                int most = (int)Math.Min(left, MostSent);
                Span<byte> record = _transport.Output.GetSpan(most + RecordKeys.Overhead);
                while (length < most)
                {
                    if (piece.IsEmpty)
                    {
                        piece = pieces[next++].Span;
                        if (_ours.TakesTwo && piece.Length >= WorthApart && piece.Length > most - length)
                            break;
                    }

                    int count = Math.Min(piece.Length, most - length);
                    piece[..count].CopyTo(record[(RecordKeys.Header + length)..]);
                    piece = piece[count..];
                    length += count;
                }

                _ours.Seal(RecordType.Application, record[..(length + RecordKeys.Overhead)]);
                _transport.Output.Advance(length + RecordKeys.Overhead);
                left -= length;
            }
        }
    }

    /// <summary>Goes on with the next key, if the client has asked for it or this one is worn.</summary>
    private void KeepKey()
    {
        if (!_owesUpdate && _ours!.Count < _mostRecords)
            return;
        _owesUpdate = false;
        Send(RecordType.Handshake, [HandshakeType.KeyUpdate, 0, 0, 1, 0]);
        _ours!.Update();
    }

    // ---- What reads -------------------------------------------------------------------------------------------

    private sealed class Reader(TlsPipe pipe) : PipeReader
    {
        private ReadOnlySequence<byte> _given;
        private int _examined; // of the text: the reader wants more than that

        /// <summary>What the client said, and was not read.</summary>
        public PooledBuffer Text { get; } = new();

        public void Release() => Text.Release();

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (TryRead(out ReadResult result))
                return new ValueTask<ReadResult>(result);
            while (true) // and not by calling itself: a client may send records that say nothing for as long as they are let
            {
                ValueTask<ReadResult> reading = pipe._transport.Input.ReadAsync(cancellationToken);
                if (!reading.IsCompletedSuccessfully)
                    return ReadSlowly(reading, cancellationToken);
                if (Take(reading.Result, out result))
                    return new ValueTask<ReadResult>(result);
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<ReadResult> ReadSlowly(ValueTask<ReadResult> reading, CancellationToken cancellationToken)
        {
            while (true)
            {
                if (Take(await reading.ConfigureAwait(false), out ReadResult result))
                    return result;
                reading = pipe._transport.Input.ReadAsync(cancellationToken);
            }
        }

        /// <summary>False when what came is not a whole record yet, or says nothing to the reader.</summary>
        private bool Take(in ReadResult read, out ReadResult result)
        {
            bool isCanceled = read.IsCanceled, isDone = pipe.Take(read) || pipe._isEnded || isCanceled;
            result = isDone ? Result(isCanceled) : default;
            return isDone;
        }

        private ReadResult Result(bool isCanceled = false)
        {
            _given = new ReadOnlySequence<byte>(Text.WrittenMemory);
            return new ReadResult(_given, isCanceled, pipe._isEnded);
        }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            if (Text.Length <= _examined && !pipe._isEnded)
                return false;
            result = Result();
            return true;
        }

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            int used = LengthTo(consumed), seen = LengthTo(examined);
            _given = default;
            Text.Consume(used); // gives its memory back once all of it is
            _examined = seen - used;
        }

        /// <summary>Not GetOffset, which counts from the start of the array.</summary>
        private int LengthTo(SequencePosition position) => (int)_given.Slice(_given.Start, position).Length;

        public override void CancelPendingRead() => pipe._transport.Input.CancelPendingRead();

        public override void Complete(Exception? exception = null)
        {
        }
    }

    // ---- What writes --------------------------------------------------------------------------------------------

    private sealed class Writer(TlsPipe pipe) : PipeWriter, IWritesWhole, ITakesPieces, IHasLane
    {
        public Lane Lane => pipe._lane;

        private readonly PooledBuffer _text = new();

        public void Release() => _text.Release();

        public override bool CanGetUnflushedBytes => true;
        public override long UnflushedBytes => _text.Length;
        public override Memory<byte> GetMemory(int sizeHint = 0) => _text.GetMemory(sizeHint);
        public override Span<byte> GetSpan(int sizeHint = 0) => _text.GetSpan(sizeHint);
        public override void Advance(int bytes) => _text.Advance(bytes);

        /// <summary>A large piece goes from where it is into its records.</summary>
        public void WriteWhole(ReadOnlySpan<byte> bytes)
        {
            if (_text.Length > 0)
            {
                // The head of the response and the beginning of its body in one record
                int first = Math.Min(Math.Max(MostSent - _text.Length, 0), bytes.Length);
                if (first < bytes.Length && pipe._ours!.TakesTwo)
                    first = 0; // it needs no copy, but alone
                _text.Write(bytes[..first]);
                bytes = bytes[first..];
                pipe.Encrypt(_text);
                _text.Clear();
            }

            pipe.Encrypt(bytes);
        }

        int ITakesPieces.Worth => 0;

        bool ITakesPieces.ReadsLater => false;

        int ITakesPieces.AtOnce => MostSent;

        /// <summary>They are read before this returns: what leaves is made of them.</summary>
        ValueTask<FlushResult> ITakesPieces.SendAsync(ReadOnlySpan<ReadOnlyMemory<byte>> pieces)
        {
            pipe.Encrypt(_text);
            _text.Release();
            pipe.Encrypt(pieces);
            return FlushAsync();
        }

        ValueTask<FlushResult> ITakesPieces.SendAsync(PooledBuffer bytes)
        {
            pipe.Encrypt(_text);
            _text.Release();
            pipe.Encrypt(bytes);
            return FlushAsync();
        }

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            if (_text.Length > 0)
            {
                pipe.Encrypt(_text);
                _text.Release();
            }

            return pipe._isBroken ? new ValueTask<FlushResult>(new FlushResult(isCanceled: false, isCompleted: true)) : pipe._transport.Output.FlushAsync(cancellationToken);
        }

        public override void CancelPendingFlush() => pipe._transport.Output.CancelPendingFlush();

        public override void Complete(Exception? exception = null)
        {
        }
    }
}
