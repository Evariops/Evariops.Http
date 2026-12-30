namespace Evariops.Http.Hosting;

/// <summary>Why the server cuts connections (<see cref="ConnectionWatch.Cut"/>): the log says it, and the metrics count by it.</summary>
internal static class CutReasons
{
    public const string TooSlow = "The client is too slow.";

    /// <summary>A WebSocket has asked whether it is there.</summary>
    public const string NoAnswer = "The client does not answer.";

    /// <summary>It was told that nothing more comes, and is waited for.</summary>
    public const string NoEnd = "The client does not end its side.";

    public const string LongHandshake = "The TLS handshake took too long.";

    public const string NoMemory = "There is no memory left for what its client does not take.";

    /// <summary>Nothing more leaves, and it is not known why: whoever asked is told of what failed.</summary>
    public const string NoWay = "The server cannot send to its client any more.";

    /// <summary>For the connections that are left in the end. That is told once, and not of each.</summary>
    public const string ServerStops = "The server stops.";
}
