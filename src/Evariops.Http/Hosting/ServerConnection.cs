using System.IO.Pipelines;
using System.Net;
using System.Runtime.CompilerServices;
using Evariops.Http.Tls;

namespace Evariops.Http.Hosting;

/// <summary>A connection of the server, whatever carries it.</summary>
internal abstract class ServerConnection : ConnectionWatch
{
    private const int ForItsEnd = 5; // seconds

    protected enum Phase
    {
        Served,
        Ending,   // the engine has done with it, and its last bytes leave
        HasEnded, // they have, and the client is to end its side
    }

    private volatile Phase _phase;
    private Phase _seen; // these two are the timer's
    private int _seconds;

    /// <param name="received">What its client sends.</param>
    /// <param name="stopping">Cancelled when the server stops.</param>
    protected ServerConnection(PipeReader received, CancellationToken stopping)
        : base(received, stopping)
    {
    }

    /// <summary>One that is no row of bytes.</summary>
    protected ServerConnection(CancellationToken stopping)
        : base(stopping)
    {
    }

    /// <summary>Where the client is, or the proxy that carries its bytes and has said so.</summary>
    public sealed override IPEndPoint? Client => Proxied ?? Peer;

    /// <summary>Where what connected is, or null: it has left already.</summary>
    protected abstract IPEndPoint? Peer { get; }

    /// <summary>Where the client is by what a proxy has said as the connection began (<see cref="ProxyHeader"/>), or null: nothing was said of one.</summary>
    public IPEndPoint? Proxied { get; protected set; }

    /// <summary>Its place among those of the server (<see cref="Roster{T}"/>).</summary>
    public int Place { get; set; }

    /// <summary>The address that it counts for, once it does (<see cref="ClientCounts"/>).</summary>
    public ulong? CountsFor { get; set; }

    /// <summary>Serves it until it is over, as its endpoint wants.</summary>
    public abstract Task ServeAsync(Router router, TlsOffer? tls, bool isHttp2);

    /// <summary>The engine has done with it: what was written leaves, then it ends.</summary>
    public abstract Task EndAsync();

    /// <summary>In the place of <see cref="ServeAsync"/>: there are too many already. Nobody waits for its end.</summary>
    /// <param name="failed">Told of what goes wrong with that.</param>
    public void Refuse(Action<Exception> failed) => _ = RefuseAsync(failed);

    private async Task RefuseAsync(Action<Exception> failed)
    {
        try
        {
            await DropAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            failed(e);
        }
    }

    /// <summary>Ends it, with nothing served.</summary>
    protected abstract ValueTask DropAsync();

    protected void Enter(Phase phase) => _phase = phase;

    /// <summary>Once a second, by the server's timer.</summary>
    public void Tick()
    {
        Phase phase = _phase;
        if (phase == Phase.Served)
        {
            Look();
            return;
        }

        if (phase != _seen)
        {
            _seen = phase;
            _seconds = 0;
        }

        if (phase == Phase.Ending ? Patience.IsStuck(++_seconds) : ++_seconds > ForItsEnd) // for a client to take the end of the last response, then to end its side
            Cut(CutReasons.NoEnd);
    }
}

/// <summary>A connection that is a row of bytes each way: HTTP/1.1 and HTTP/2, over TLS or in clear.</summary>
internal abstract class ByteConnection(PipeReader received, CancellationToken stopping) : ServerConnection(received, stopping)
{
    /// <summary>What the engine reads and writes.</summary>
    protected abstract IDuplexPipe Transport { get; }

    /// <summary>Before the engine serves it.</summary>
    protected virtual void Begin()
    {
    }

    private bool _hasBegun;

    /// <summary>Reads what a proxy says before the bytes of its client. <see cref="ProxyHeader.Answer.More"/>: the connection is over, without it. A silent one waits as long as for a first request.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<ProxyHeader.Answer> ReadProxyHeaderAsync()
    {
        Begin();
        _hasBegun = true;
        PipeReader input = Transport.Input;
        try
        {
            for (bool isSilent = true; ;)
            {
                ValueTask<ReadResult> reading = input.ReadAsync();
                if (!reading.IsCompleted)
                    Waits(isSilent ? For.Request : For.Head);
                ReadResult read = await reading.ConfigureAwait(false);
                ProxyHeader.Answer answer = ProxyHeader.Read(read.Buffer, out ProxyHeader header);
                if (answer == ProxyHeader.Answer.Whole)
                {
                    input.AdvanceTo(read.Buffer.GetPosition(header.Length));
                    Waits(For.Nothing);
                    Proxied = header.Client;
                    IsTls = header.IsTls;
                    return answer;
                }

                isSilent = read.Buffer.IsEmpty;
                input.AdvanceTo(read.Buffer.Start, read.Buffer.End);
                if (answer == ProxyHeader.Answer.Wrong || read.IsCompleted || read.IsCanceled)
                    return answer;
            }
        }
        catch (Exception e) when (HttpEngine.IsEnd(e))
        {
            return ProxyHeader.Answer.More; // it was cut
        }
    }

    public override Task ServeAsync(Router router, TlsOffer? tls, bool isHttp2)
    {
        if (!_hasBegun)
            Begin();
        return tls is null ? HttpEngine.ServeAsync(Transport, router, this, isHttp2) : HttpEngine.ServeTls(Transport, router, this, tls);
    }
}

/// <summary>An address that the server listens to.</summary>
internal abstract class ServerListener : IAsyncDisposable
{
    public abstract IPEndPoint Address { get; }

    /// <summary>The next connection, or null once the address is no longer listened to.</summary>
    public abstract ValueTask<ServerConnection?> AcceptAsync();

    /// <summary>Accepts no more. The connections that were accepted go on.</summary>
    public abstract ValueTask UnbindAsync();

    /// <summary>Once nobody waits for a connection.</summary>
    public abstract ValueTask DisposeAsync();
}
