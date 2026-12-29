using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Evariops.Http.Buffers;

namespace Evariops.Http.Tls;

/// <summary>
/// TLS between a connection and what serves it. OpenSSL does the handshake and the records: it reads them from where the transport
/// received them, and writes them where it sends them from. All that is written between two flushes leaves in as few records as can be.
/// </summary>
internal sealed class TlsPipe : IDuplexPipe
{
    private const int Record = 16 * 1024;

    private readonly IDuplexPipe _transport;
    private readonly Lock _hold = new(); // OpenSSL serves a connection to one thread at a time
    private nint _ssl;
    private ReadOnlySequence<byte> _records; // received, and not read by OpenSSL yet
    private bool _hasWritten;                // OpenSSL has, since the transport was last flushed
    private Exception? _failure;             // of the transport, while OpenSSL was writing to it

    private TlsPipe(IDuplexPipe transport, TlsCertificate certificate)
    {
        _transport = transport;
        nint both = OpenSsl.BIO_new(s_method);
        _ssl = OpenSsl.SSL_new(certificate.Handle);
        if (_ssl == 0 || both == 0)
            throw new InvalidOperationException($"TLS cannot begin: {OpenSsl.LastError()}.");
        OpenSsl.BIO_set_init(both, 1);
        OpenSsl.SSL_set_bio(_ssl, both, both); // it is its own now
        OpenSsl.SSL_set_accept_state(_ssl);
        Input = new Reader(this);
        Output = new Writer(this);
    }

    public PipeReader Input { get; }

    public PipeWriter Output { get; }

    /// <summary>Whether the client and the server agreed on HTTP/2.</summary>
    public bool IsHttp2 { get; private set; }

    // ---- The beginning and the end --------------------------------------------------------------------------

    /// <summary>Null when the client and the server do not agree, or when the client leaves.</summary>
    public static async Task<TlsPipe?> AcceptAsync(IDuplexPipe transport, TlsCertificate certificate)
    {
        var pipe = new TlsPipe(transport, certificate);
        bool isAgreed = false;
        try
        {
            isAgreed = await pipe.ShakeAsync().ConfigureAwait(false);
            return isAgreed ? pipe : null;
        }
        finally
        {
            if (!isAgreed)
                pipe.Free(); // however it ended: OpenSSL's memory is not the collector's
        }
    }

    private async Task<bool> ShakeAsync()
    {
        while (true)
        {
            ReadResult read = await _transport.Input.ReadAsync().ConfigureAwait(false);
            if (read.IsCanceled || (read.IsCompleted && read.Buffer.IsEmpty))
                return false;
            int state = Shake(read.Buffer);
            if (state >= 0)
                _transport.Input.AdvanceTo(_used); // what is left is the first request
            if (HasWritten())
                await _transport.Output.FlushAsync().ConfigureAwait(false);
            if (state != 0)
                return state > 0;
        }
    }

    /// <summary>1: agreed. 0: more has to come. -1: it failed.</summary>
    private unsafe int Shake(in ReadOnlySequence<byte> records)
    {
        _records = records;
        TlsPipe? outer = Begin();
        int result = OpenSsl.SSL_do_handshake(_ssl), reason = result == 1 ? 0 : OpenSsl.SSL_get_error(_ssl, result);
        End(outer);
        _used = _records.Start;
        _records = default;
        if (result != 1)
            return reason == OpenSsl.WantRead ? 0 : -1;
        byte* name;
        uint length;
        OpenSsl.SSL_get0_alpn_selected(_ssl, &name, &length);
        IsHttp2 = new ReadOnlySpan<byte>(name, (int)length).SequenceEqual("h2"u8);
        return 1;
    }

    /// <summary>Tells the client that nothing more comes, and ends.</summary>
    public async ValueTask EndAsync()
    {
        bool hasRecords;
        lock (_hold)
        {
            if (_ssl == 0)
                return;
            TlsPipe? outer = Begin();
            _ = OpenSsl.SSL_shutdown(_ssl);
            End(outer);
            hasRecords = HasWritten();
        }

        try
        {
            if (hasRecords)
                await _transport.Output.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            Free();
        }
    }

    private void Free()
    {
        lock (_hold)
        {
            nint ssl = _ssl;
            _ssl = 0;
            if (ssl != 0)
                OpenSsl.SSL_free(ssl);
        }

        ((Reader)Input).Release();
        ((Writer)Output).Release();
    }

    // ---- Between OpenSSL and the transport ------------------------------------------------------------------
    // OpenSSL reads and writes through callbacks, called on this thread from inside its own functions, for the pipe that called them.

    [ThreadStatic]
    private static TlsPipe? t_current;

    private SequencePosition _used; // up to where the handshake read

    private static readonly nint s_method = MakeMethod();

    private static unsafe nint MakeMethod()
    {
        const int IsSourceAndSink = 0x0400;
        nint method = OpenSsl.BIO_meth_new(OpenSsl.BIO_get_new_index() | IsSourceAndSink, "a connection");
        if (method == 0 || OpenSsl.BIO_meth_set_read(method, &OnRead) != 1 || OpenSsl.BIO_meth_set_write(method, &OnWrite) != 1 || OpenSsl.BIO_meth_set_ctrl(method, &OnControl) != 1)
            throw new InvalidOperationException($"TLS cannot begin: {OpenSsl.LastError()}.");
        return method;
    }

    private TlsPipe? Begin()
    {
        TlsPipe? outer = t_current;
        t_current = this;
        OpenSsl.ERR_clear_error();
        return outer;
    }

    private static void End(TlsPipe? outer) => t_current = outer;

    private bool HasWritten()
    {
        bool has = _hasWritten;
        _hasWritten = false;
        return has;
    }

    private const int ReadAndRetry = 0x01 | 0x08, Retries = 0x0F;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnRead(nint bio, byte* into, int length)
    {
        OpenSsl.BIO_clear_flags(bio, Retries);
        TlsPipe pipe = t_current!;
        int read = 0;
        while (read < length && !pipe._records.IsEmpty)
        {
            ReadOnlySpan<byte> first = pipe._records.FirstSpan;
            int count = Math.Min(length - read, first.Length);
            first[..count].CopyTo(new Span<byte>(into + read, count));
            read += count;
            pipe._records = pipe._records.Slice(count);
        }

        if (read > 0)
            return read;
        OpenSsl.BIO_set_flags(bio, ReadAndRetry);
        return -1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnWrite(nint bio, byte* from, int length)
    {
        OpenSsl.BIO_clear_flags(bio, Retries);
        TlsPipe pipe = t_current!;
        try
        {
            // In one piece, that the kernel takes as it is
            PipeWriter output = pipe._transport.Output;
            new ReadOnlySpan<byte>(from, length).CopyTo(output.GetSpan(length));
            output.Advance(length);
            pipe._hasWritten = true;
            return length;
        }
        catch (Exception e)
        {
            pipe._failure = e; // it cannot go through OpenSSL
            return -1;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint OnControl(nint bio, int command, nint number, nint pointer)
    {
        const int Flush = 11, Duplicate = 12;
        return command is Flush or Duplicate ? 1 : 0;
    }

    private enum Got
    {
        Nothing,
        Bytes,
        End,
    }

    /// <summary>Adds what <paramref name="records"/> say to <paramref name="into"/>. All of them are read when it returns.</summary>
    private unsafe Got Decrypt(in ReadOnlySequence<byte> records, PooledBuffer into)
    {
        lock (_hold)
        {
            if (_ssl == 0)
                return Got.End;
            _records = records;
            TlsPipe? outer = Begin();
            try
            {
                Got got = Got.Nothing;
                while (!_records.IsEmpty || OpenSsl.SSL_has_pending(_ssl) != 0)
                {
                    Span<byte> room = into.GetSpan((int)Math.Clamp(_records.Length, 1024, Record));
                    int length;
                    fixed (byte* to = room)
                        length = OpenSsl.SSL_read(_ssl, to, room.Length);
                    if (length > 0)
                    {
                        into.Advance(length);
                        got = Got.Bytes;
                        continue;
                    }

                    int reason = OpenSsl.SSL_get_error(_ssl, length);
                    if (reason == OpenSsl.WantRead)
                        return got; // it has read all there was, and holds the beginning of a record
                    OpenSsl.ERR_clear_error();
                    _isEnded = true; // and has written the alert that says why, if there is a reason
                    return got == Got.Nothing ? Got.End : got;
                }

                return got;
            }
            finally
            {
                End(outer);
                _records = default;
            }
        }
    }

    private bool _isEnded; // the client said that it sends nothing more, or sent what is no record

    private unsafe void Encrypt(ReadOnlySpan<byte> text)
    {
        lock (_hold)
        {
            if (_ssl == 0)
                return;
            TlsPipe? outer = Begin();
            try
            {
                fixed (byte* from = text)
                {
                    for (int at = 0; at < text.Length;)
                    {
                        int written = OpenSsl.SSL_write(_ssl, from + at, Math.Min(text.Length - at, Record));
                        if (written <= 0)
                            throw _failure ?? new IOException($"TLS cannot go on: {OpenSsl.LastError()}.");
                        at += written;
                    }
                }
            }
            finally
            {
                End(outer);
            }
        }
    }

    // ---- What the server reads ------------------------------------------------------------------------------

    private sealed class Reader(TlsPipe pipe) : PipeReader
    {
        private readonly PooledBuffer _text = new();
        private ReadOnlySequence<byte> _given;
        private bool _hasBegun;
        private int _examined; // of the text: the reader wants more than that

        public void Release() => _text.Release();

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (!_hasBegun)
            {
                _hasBegun = true;
                pipe.Decrypt(default, _text); // what OpenSSL read with the end of the handshake
            }

            if (_text.Length > _examined || pipe._isEnded)
                return new ValueTask<ReadResult>(Result(pipe._isEnded));
            ValueTask<ReadResult> reading = pipe._transport.Input.ReadAsync(cancellationToken);
            if (!reading.IsCompletedSuccessfully)
                return ReadSlowly(reading);
            ReadResult read = reading.Result;
            return Take(read, out ReadResult result) ? new ValueTask<ReadResult>(result) : ReadAsync(cancellationToken);
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<ReadResult> ReadSlowly(ValueTask<ReadResult> reading)
        {
            while (true)
            {
                ReadResult read = await reading.ConfigureAwait(false);
                if (Take(read, out ReadResult result))
                    return result;
                reading = pipe._transport.Input.ReadAsync();
            }
        }

        /// <summary>False when what came is not a whole record yet, or says nothing to the reader.</summary>
        private bool Take(in ReadResult read, out ReadResult result)
        {
            Got got = pipe.Decrypt(read.Buffer, _text);
            pipe._transport.Input.AdvanceTo(read.Buffer.End);
            if (got == Got.Nothing && !read.IsCompleted && !read.IsCanceled)
            {
                result = default;
                return false;
            }

            pipe._isEnded |= read.IsCompleted;
            result = Result(pipe._isEnded, read.IsCanceled);
            return true;
        }

        private ReadResult Result(bool isEnded, bool isCanceled = false)
        {
            _given = new ReadOnlySequence<byte>(_text.WrittenMemory);
            return new ReadResult(_given, isCanceled, isEnded);
        }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            if (_text.Length <= _examined && !pipe._isEnded)
                return false;
            result = Result(pipe._isEnded);
            return true;
        }

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            int used = LengthTo(consumed), seen = LengthTo(examined);
            _given = default;
            _text.Consume(used); // gives its memory back once all of it is
            _examined = seen - used;
        }

        /// <summary>Not GetOffset, which counts from the start of the array.</summary>
        private int LengthTo(SequencePosition position) => (int)_given.Slice(_given.Start, position).Length;

        public override void CancelPendingRead() => pipe._transport.Input.CancelPendingRead();

        public override void Complete(Exception? exception = null)
        {
        }
    }

    // ---- What it writes ---------------------------------------------------------------------------------------

    private sealed class Writer(TlsPipe pipe) : PipeWriter, IWritesWhole
    {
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
                int first = Math.Min(Math.Max(Record - _text.Length, 0), bytes.Length);
                _text.Write(bytes[..first]);
                bytes = bytes[first..];
                pipe.Encrypt(_text.Written);
                _text.Clear();
            }

            pipe.Encrypt(bytes);
        }

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            if (_text.Length > 0)
            {
                pipe.Encrypt(_text.Written);
                _text.Release();
            }

            return pipe._transport.Output.FlushAsync(cancellationToken);
        }

        public override void CancelPendingFlush() => pipe._transport.Output.CancelPendingFlush();

        public override void Complete(Exception? exception = null)
        {
        }
    }
}
