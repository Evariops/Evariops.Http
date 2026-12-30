using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Evariops.Http.Tests.Tls;

namespace Evariops.Http.Tests.Quic;

/// <summary>
/// A client of QUIC that is not ours, over the network: the system's OpenSSL, which has its own packets, losses and streams. .NET's own client has no key exchange that this
/// server takes. It checks the certificate and its name.
/// </summary>
/// <remarks>OpenSSL is never made to wait: what cannot go on is tried again a millisecond later. One thread at a time calls it for a connection and its streams.</remarks>
internal sealed class OpenSslQuic : IAsyncDisposable
{
    private const int SetGroups = 92, SetName = 55, Verify = 1, NoStreamByDefault = 0, AcceptStreams = 1, OneWay = 1, NoBlock = 1;

    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(20);

    [StructLayout(LayoutKind.Sequential)]
    private struct CloseInfo
    {
        public ulong Error, FrameType;
        public nint Reason;
        public nuint ReasonLength;
        public uint Flags;
    }

    [DllImport(OpenSsl.Ssl)] private static extern nint OSSL_QUIC_client_method();
    [DllImport(OpenSsl.Ssl)] private static extern nint SSL_CTX_new(nint method);
    [DllImport(OpenSsl.Ssl)] private static extern void SSL_CTX_free(nint context);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_CTX_ctrl(nint context, int command, CLong number, byte[] text);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_CTX_load_verify_locations(nint context, byte[] file, nint directory);
    [DllImport(OpenSsl.Ssl)] private static extern void SSL_CTX_set_verify(nint context, int mode, nint callback);
    [DllImport(OpenSsl.Ssl)] private static extern nint SSL_new(nint context);
    [DllImport(OpenSsl.Ssl)] private static extern void SSL_free(nint ssl);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_ctrl(nint ssl, int command, CLong number, byte[] text);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_set1_host(nint ssl, byte[] name);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_set_alpn_protos(nint ssl, byte[] names, uint length);
    [DllImport(OpenSsl.Ssl)] private static extern void SSL_set_bio(nint ssl, nint read, nint write);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_set1_initial_peer_addr(nint ssl, nint address);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_set_blocking_mode(nint ssl, int isBlocking);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_set_default_stream_mode(nint ssl, uint mode);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_set_incoming_stream_policy(nint ssl, int policy, ulong error);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_connect(nint ssl);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_get_error(nint ssl, int result);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_handle_events(nint ssl);
    [DllImport(OpenSsl.Ssl)] private static extern nint SSL_new_stream(nint ssl, ulong flags);
    [DllImport(OpenSsl.Ssl)] private static extern nint SSL_accept_stream(nint ssl, ulong flags);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_shutdown_ex(nint ssl, ulong flags, ref ulong error, nuint size);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_get_conn_close_info(nint ssl, out CloseInfo info, nuint size);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_read_ex(nint ssl, ref byte into, nuint length, out nuint count);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_write_ex(nint ssl, ref byte from, nuint length, out nuint count);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_stream_conclude(nint ssl, ulong flags);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_get_stream_read_state(nint ssl);
    [DllImport(OpenSsl.Ssl)] private static extern int SSL_get_stream_read_error_code(nint ssl, out ulong error);
    [DllImport(OpenSsl.Crypto)] private static extern nint BIO_new_dgram(int socket, int closes);
    [DllImport(OpenSsl.Crypto)] private static extern nint BIO_ADDR_new();
    [DllImport(OpenSsl.Crypto)] private static extern void BIO_ADDR_free(nint address);
    [DllImport(OpenSsl.Crypto)] private static extern int BIO_ADDR_rawmake(nint address, int family, byte[] bytes, nuint length, ushort port);
    [DllImport(OpenSsl.Crypto)] private static extern CULong ERR_get_error();
    [DllImport(OpenSsl.Crypto)] private static extern void ERR_clear_error();
    [DllImport(OpenSsl.Crypto)] private static extern void ERR_error_string_n(CULong error, byte[] into, nuint length);

    /// <summary>A stream, of either end.</summary>
    public sealed class Stream(OpenSslQuic connection, nint ssl) : IDisposable
    {
        private const int ZeroReturn = 6, WantRead = 2, WantWrite = 3, IsReset = 5;
        private bool _isFree;

        /// <summary>Sends all of this, as the server takes it.</summary>
        public async Task WriteAsync(ReadOnlyMemory<byte> bytes, bool ends = false)
        {
            while (!bytes.IsEmpty)
            {
                int sent = connection.Try(() =>
                {
                    int result = SSL_write_ex(Open(), ref MemoryMarshal.GetReference(bytes.Span), (nuint)bytes.Length, out nuint count);
                    return result == 1 ? (int)count : Result(result);
                });
                bytes = bytes[sent..];
                if (sent == 0)
                    await connection.PauseAsync();
            }

            if (ends)
                connection.Try(() => SSL_stream_conclude(Open(), 0) == 1 ? 1 : throw Failure("ends no stream"));
        }

        /// <summary>What has come, once something has, or 0: the server has ended the stream.</summary>
        /// <exception cref="IOException">The server gave it up, or the connection is over.</exception>
        public async Task<int> ReadAsync(Memory<byte> into)
        {
            while (true)
            {
                bool isEnded = false;
                int came = connection.Try(() =>
                {
                    int result = SSL_read_ex(Open(), ref MemoryMarshal.GetReference(into.Span), (nuint)into.Length, out nuint count);
                    if (result == 1)
                        return (int)count;
                    isEnded = SSL_get_error(ssl, result) == ZeroReturn;
                    if (!isEnded && SSL_get_stream_read_state(ssl) == IsReset && SSL_get_stream_read_error_code(ssl, out ulong error) == 1)
                        throw new IOException($"The server gave the stream up: {error:x}.");
                    return isEnded ? 0 : Result(result);
                });
                if (came > 0 || isEnded)
                    return came;
                await connection.PauseAsync();
            }
        }

        public async Task<byte[]> ReadAllAsync()
        {
            var all = new MemoryStream();
            var piece = new byte[64 * 1024];
            for (int count; (count = await ReadAsync(piece)) > 0;)
                all.Write(piece, 0, count);
            return all.ToArray();
        }

        private nint Open() => _isFree ? throw new IOException("The stream is closed.") : ssl;

        private int Result(int result) => SSL_get_error(ssl, result) is WantRead or WantWrite ? 0 : throw Failure("goes on with no stream");

        /// <summary>It is of no use any more: what was not sent nor read is given up, and the server hears so.</summary>
        public void Dispose()
        {
            connection.Try(() =>
            {
                if (!_isFree)
                    SSL_free(ssl);
                _isFree = true;
                return 0;
            });
        }
    }

    private readonly Lock _hold = new();
    private readonly Socket _socket;
    private readonly CancellationTokenSource _over = new();
    private readonly List<Stream> _streams = [];
    private nint _context, _ssl;
    private Task _goesOn = Task.CompletedTask;

    private OpenSslQuic(EndPoint server, string certificateFile, string groups, string protocol, string host)
    {
        var address = (IPEndPoint)server;
        _socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp) { Blocking = false, ReceiveBufferSize = 4 * 1024 * 1024 };
        _socket.Bind(new IPEndPoint(address.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Loopback : IPAddress.IPv6Loopback, 0));
        _context = SSL_CTX_new(OSSL_QUIC_client_method());
        Check(SSL_CTX_ctrl(_context, SetGroups, new CLong(0), Text(groups)) == 1);
        Check(SSL_CTX_load_verify_locations(_context, Text(certificateFile), 0) == 1);
        SSL_CTX_set_verify(_context, Verify, 0);
        _ssl = SSL_new(_context);
        Check(SSL_ctrl(_ssl, SetName, new CLong(0), Text(host)) == 1);
        Check(SSL_set1_host(_ssl, Text(host)) == 1);
        byte[] name = Encoding.ASCII.GetBytes(protocol);
        Check(SSL_set_alpn_protos(_ssl, [(byte)name.Length, .. name], (uint)name.Length + 1) == 0);
        nint bio = BIO_new_dgram((int)_socket.Handle, 0), peer = BIO_ADDR_new();
        SSL_set_bio(_ssl, bio, bio);
        byte[] bytes = address.Address.GetAddressBytes();
        Check(BIO_ADDR_rawmake(peer, address.AddressFamily == AddressFamily.InterNetwork ? 2 : OperatingSystem.IsWindows() ? 23 : 10, bytes, (nuint)bytes.Length, (ushort)IPAddress.HostToNetworkOrder((short)address.Port)) == 1);
        Check(SSL_set1_initial_peer_addr(_ssl, peer) == 1);
        BIO_ADDR_free(peer);
        Check(SSL_set_blocking_mode(_ssl, 0) == 1);
        Check(SSL_set_default_stream_mode(_ssl, NoStreamByDefault) == 1);
        Check(SSL_set_incoming_stream_policy(_ssl, AcceptStreams, 0) == 1);
    }

    /// <summary>Connects, and agrees on TLS and on the protocol.</summary>
    /// <param name="server">Where the server is.</param>
    /// <param name="certificateFile">The certificate that the client trusts.</param>
    /// <param name="groups">Its groups, as OpenSSL names them: <c>MLKEM1024</c> for the strict profile, <c>X25519MLKEM768</c> for that of browsers.</param>
    /// <param name="protocol">The protocol above.</param>
    /// <param name="host">The host that it asks for, and that the certificate has to be of.</param>
    public static async Task<OpenSslQuic> ConnectAsync(EndPoint server, string certificateFile, string groups = "MLKEM1024", string protocol = "h3", string host = "localhost")
    {
        const int WantRead = 2, WantWrite = 3;
        var connection = new OpenSslQuic(server, certificateFile, groups, protocol, host);
        try
        {
            while (connection.Try(() =>
            {
                int result = SSL_connect(connection._ssl);
                return result == 1 ? 1 : SSL_get_error(connection._ssl, result) is WantRead or WantWrite ? 0 : throw Failure($"does not connect ({connection.Closed:x})");
            }) == 0)
                await connection.PauseAsync();
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }

        connection._goesOn = connection.GoOnAsync();
        return connection;
    }

    /// <summary>What nobody asks for: it acknowledges what comes, and sends again what does not go through.</summary>
    private async Task GoOnAsync()
    {
        while (!_over.IsCancellationRequested)
        {
            Try(() => SSL_handle_events(_ssl));
            await Task.Delay(2, CancellationToken.None);
        }
    }

    private T Try<T>(Func<T> calls)
    {
        lock (_hold)
        {
            ObjectDisposedException.ThrowIf(_ssl == 0, this);
            ERR_clear_error();
            return calls();
        }
    }

    private readonly long _until = Environment.TickCount64 + (long)s_patience.TotalMilliseconds;

    private Task PauseAsync() => Environment.TickCount64 < _until ? Task.Delay(1, TestContext.Current.CancellationToken) : throw new TimeoutException("The server does not go on.");

    /// <summary>A stream of the client. It waits for the server to let it have one more.</summary>
    public async Task<Stream> OpenAsync(bool isBidirectional = true)
    {
        nint stream;
        while ((stream = Try(() => Closed is null ? SSL_new_stream(_ssl, isBidirectional ? 0u : OneWay) : throw Failure("has no stream"))) == 0)
            await PauseAsync();
        return Keep(new Stream(this, stream));
    }

    /// <summary>The next stream of the server.</summary>
    public async Task<Stream> AcceptAsync()
    {
        nint stream;
        while ((stream = Try(() => SSL_accept_stream(_ssl, NoBlock))) == 0)
            await PauseAsync();
        return Keep(new Stream(this, stream));
    }

    private Stream Keep(Stream stream)
    {
        lock (_streams)
            _streams.Add(stream);
        return stream;
    }

    /// <summary>The error that the connection is over with, or null: it is not.</summary>
    public long? Closed => SSL_get_conn_close_info(_ssl, out CloseInfo info, (nuint)Marshal.SizeOf<CloseInfo>()) == 1 ? (long)info.Error : null;

    /// <summary>The error that the server ends it with, once it does.</summary>
    public async Task<long> ClosedAsync()
    {
        while (true)
        {
            if (Try(() => Closed) is { } error)
                return error;
            await PauseAsync();
        }
    }

    /// <summary>Ends it, and says why.</summary>
    public void Close(long error)
    {
        const ulong Rapid = 1, NoStreamFlush = 2, DoesNotBlock = 4;
        Try(() =>
        {
            ulong code = (ulong)error;
            return SSL_shutdown_ex(_ssl, Rapid | NoStreamFlush | DoesNotBlock, ref code, 2 * sizeof(ulong));
        });
    }

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text + "\0");

    private static IOException Failure(string what)
    {
        var text = new byte[256];
        ERR_error_string_n(ERR_get_error(), text, (nuint)text.Length);
        return new IOException($"OpenSSL {what}: {Encoding.UTF8.GetString(text).TrimEnd('\0')}.");
    }

    private static void Check(bool isDone)
    {
        if (!isDone)
            throw Failure("refuses");
    }

    public async ValueTask DisposeAsync()
    {
        await _over.CancelAsync();
        await _goesOn;
        Stream[] streams;
        lock (_streams)
            streams = [.. _streams];
        if (_ssl != 0)
        {
            foreach (Stream stream in streams)
                stream.Dispose();
        }

        lock (_hold)
        {
            SSL_free(_ssl);
            SSL_CTX_free(_context);
            (_ssl, _context) = (0, 0);
        }

        _socket.Dispose();
        _over.Dispose();
    }
}
