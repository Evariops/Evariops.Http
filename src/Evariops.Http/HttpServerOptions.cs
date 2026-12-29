namespace Evariops.Http;

/// <summary>What a server may be told beside its endpoints.</summary>
public sealed class HttpServerOptions
{
    /// <summary>The connections served at once, all endpoints together. One more is closed as it comes. No limit unless it is told one.</summary>
    public int MaxConnections { get; init; } = int.MaxValue;

    /// <summary>How long the requests that run have to end once the server stops: 30 seconds by default. What is left is cut then.</summary>
    public TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The connections that the kernel keeps until they are accepted, for each endpoint: 512 by default.</summary>
    public int Backlog { get; init; } = 512;

    /// <summary>
    /// Told of what ended a connection and is not its client's doing: a handler that failed once its response had begun, for one. Called on the
    /// thread where it happened, several at once.
    /// </summary>
    public Action<Exception>? Failed { get; init; }
}
