using System.Net;
using System.Net.Sockets;

namespace Evariops.Http.Tests.Tls;

/// <summary>
/// A connection over TLS to a server that listens, by <see cref="OpenSslClient"/>: .NET's own client begins with none of the keys of CNSA 2.0, and does not
/// let itself be told to. An <see cref="HttpClient"/> takes this as if it were in clear.
/// </summary>
internal sealed class OpenSslStream : Stream
{
    private readonly NetworkStream _network;
    private readonly OpenSslClient _client;
    private readonly byte[] _records = new byte[32 * 1024];
    private readonly SemaphoreSlim _writes = new(1); // one reads while another writes, and OpenSSL serves one at a time

    private OpenSslStream(NetworkStream network, OpenSslClient client) => (_network, _client) = (network, client);

    /// <summary>Connects, and agrees on TLS by CNSA 2.0 and on a protocol.</summary>
    public static async Task<OpenSslStream> ConnectAsync(EndPoint server, string certificateFile, string protocol, CancellationToken cancelled, string host = "localhost") =>
        await AgreeAsync(await ConnectAsync(server, cancelled), new OpenSslClient(certificateFile, protocols: [protocol], host: host), protocol, cancelled);

    private static async Task<Socket> ConnectAsync(EndPoint server, CancellationToken cancelled)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(server, cancelled);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task<OpenSslStream> AgreeAsync(Socket socket, OpenSslClient client, string protocol, CancellationToken cancelled)
    {
        var stream = new OpenSslStream(new NetworkStream(socket, ownsSocket: true), client);
        try
        {
            while (!await stream.ShakeAsync(cancelled))
            {
                await stream._network.WriteAsync(stream._client.Take(), cancelled);
                if (!await stream.HearAsync(cancelled))
                    throw new IOException("The server left the handshake.");
            }

            await stream._network.WriteAsync(stream._client.Take(), cancelled);
            Assert.Equal(protocol, stream._client.Protocol);
            return stream;
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    /// <summary>A step of the handshake. When this client does not go on, the server is told why before anybody here is.</summary>
    private async Task<bool> ShakeAsync(CancellationToken cancelled)
    {
        try
        {
            return _client.Shake();
        }
        catch
        {
            await _network.WriteAsync(_client.Take(), cancelled);
            throw;
        }
    }

    /// <summary>What an HTTP client connects with.</summary>
    public static SocketsHttpHandler Handler(EndPoint server, string certificateFile, string protocol, string host = "localhost") =>
        new() { ConnectCallback = async (_, cancelled) => await ConnectAsync(server, certificateFile, protocol, cancelled, host) };

    /// <summary>
    /// The same of browsers, and what its addresses begin with. .NET has the TLS itself, but on Windows, whose own does not know the key exchange: it is OpenSSL's there, and the HTTP client takes that as in clear.
    /// </summary>
    /// <param name="server">Where to.</param>
    /// <param name="certificateFile">The certificate of the server, made for the run.</param>
    /// <param name="version">The version of HTTP.</param>
    /// <param name="connect">How to connect, if not as any client.</param>
    public static (string Scheme, SocketsHttpHandler Handler) WebHandler(EndPoint server, string certificateFile, Version version, Func<Task<Socket>>? connect = null)
    {
        if (OperatingSystem.IsWindows())
        {
            string protocol = version.Major == 2 ? "h2" : "http/1.1";
            return ("http", new SocketsHttpHandler
            {
                ConnectCallback = async (_, cancelled) =>
                    await AgreeAsync(connect is null ? await ConnectAsync(server, cancelled) : await connect(), new OpenSslClient(certificateFile, "X25519MLKEM768", protocols: [protocol]), protocol, cancelled),
            });
        }

        var handler = new SocketsHttpHandler { ConnectCallback = async (_, cancelled) => new NetworkStream(connect is null ? await ConnectAsync(server, cancelled) : await connect(), ownsSocket: true) };
        handler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
        return ("https", handler);
    }

    /// <summary>Says that it writes nothing more. It may still read, and the connection is there.</summary>
    public async Task EndWritingAsync(CancellationToken cancelled)
    {
        byte[] last;
        lock (_client)
        {
            Open().End();
            last = _client.Take();
        }

        await _network.WriteAsync(last, cancelled);
    }

    private async ValueTask<bool> HearAsync(CancellationToken cancelled)
    {
        int length = await _network.ReadAsync(_records, cancelled);
        lock (_client)
            Open().Receive(_records[..length]);
        return length > 0;
    }

    private bool _isClosed; // and with it the memory of OpenSSL

    private OpenSslClient Open() => _isClosed ? throw new IOException("The connection is closed.") : _client;

    private byte[] _text = [];

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
            return 0;
        while (_text.Length == 0)
        {
            lock (_client)
                _text = Open().Read();
            if (_text.Length == 0 && (_client.HasServerEnded || !await HearAsync(cancellationToken)))
                return 0;
        }

        int length = Math.Min(buffer.Length, _text.Length);
        _text.AsMemory(0, length).CopyTo(buffer);
        _text = _text[length..];
        return length;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
            return;
        await _writes.WaitAsync(cancellationToken);
        try
        {
            var records = new List<byte>();
            lock (_client)
            {
                Open().Write(buffer.ToArray());
                for (byte[] some = _client.Take(); some.Length > 0; some = _client.Take())
                    records.AddRange(some);
            }

            await _network.WriteAsync(records.ToArray(), cancellationToken);
        }
        finally
        {
            _writes.Release();
        }
    }

    /// <summary>Sends a record that none of its keys has made.</summary>
    public ValueTask SpoilAsync(Random random, CancellationToken cancelled)
    {
        var record = new byte[5 + random.Next(1, 1000)];
        random.NextBytes(record);
        (record[0], record[1], record[2], record[3], record[4]) = (23, 3, 3, (byte)((record.Length - 5) >> 8), (byte)(record.Length - 5));
        return _network.WriteAsync(record, cancelled);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    protected override void Dispose(bool disposing)
    {
        _network.Dispose();
        lock (_client)
        {
            if (!_isClosed)
                _client.Dispose();
            _isClosed = true;
        }

        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
