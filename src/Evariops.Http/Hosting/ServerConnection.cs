using System.IO.Pipelines;

namespace Evariops.Http.Hosting;

/// <summary>A connection of the server, whatever carries it.</summary>
/// <param name="received">What its client sends.</param>
/// <param name="stopping">Cancelled when the server stops.</param>
internal abstract class ServerConnection(PipeReader received, CancellationToken stopping) : ConnectionWatch(received, stopping)
{
    private const int ForLastBytes = 60; // seconds, for a client to take the end of the last response
    private const int ForItsEnd = 5;     // and then to end its side

    protected enum Phase
    {
        Served,
        Ending,   // the engine has done with it, and its last bytes leave
        HasEnded, // they have, and the client is to end its side
    }

    private volatile Phase _phase;
    private Phase _seen; // these two are the timer's
    private int _seconds;

    /// <summary>What the engine reads and writes.</summary>
    public abstract IDuplexPipe Transport { get; }

    /// <summary>Before the engine serves it.</summary>
    public virtual void Begin()
    {
    }

    /// <summary>The engine has done with it: what was written leaves, then it ends.</summary>
    public abstract Task EndAsync();

    /// <summary>In the place of <see cref="Begin"/>: there are too many already.</summary>
    public abstract void Refuse();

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

        if (++_seconds > (phase == Phase.Ending ? ForLastBytes : ForItsEnd))
            Abort("The client does not end its side.");
    }
}

/// <summary>An address that the server listens to.</summary>
internal abstract class ServerListener : IAsyncDisposable
{
    public abstract System.Net.IPEndPoint Address { get; }

    /// <summary>The next connection, or null once the address is no longer listened to.</summary>
    public abstract ValueTask<ServerConnection?> AcceptAsync();

    /// <summary>Accepts no more. The connections that were accepted go on.</summary>
    public abstract ValueTask UnbindAsync();

    /// <summary>Once nobody waits for a connection.</summary>
    public abstract ValueTask DisposeAsync();
}
