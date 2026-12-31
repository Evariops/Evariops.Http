using Evariops.Http.Hosting;

namespace Evariops.Http.WebSockets;

/// <summary>How a WebSocket is accepted (<see cref="Routes.MapWebSocket{T}(T, string, Func{WebSocketLink, ValueTask}, WebSocketAcceptContext)"/>, <see cref="Exchange.AcceptWebSocket"/>). What ASP.NET Core has too has its name here, and does the same.</summary>
public sealed class WebSocketAcceptContext
{
    private const int MostHeld = 1 << 30; // in one piece of memory

    internal static readonly WebSocketAcceptContext Default = new();

    /// <summary>
    /// Whether messages are compressed (<c>permessage-deflate</c>) for a client that offers it: false unless it is told. It takes processor time for each message, and spares the network: for text, and not for what
    /// is compressed already. The danger is that of any compression under TLS: whoever has a say in a message that has a secret too may guess it by the length of what goes by.
    /// </summary>
    public bool DangerousEnableCompression { get; init; }

    /// <summary>
    /// The silence after which the client is asked by a ping whether it is still there: 30 seconds by default, for many proxies cut a connection that is silent for a minute. It is counted by whole seconds.
    /// <see cref="TimeSpan.Zero"/> or <see cref="Timeout.InfiniteTimeSpan"/>: it is never asked.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">It is less than that.</exception>
    public TimeSpan KeepAliveInterval { get; init => field = Checked(value); } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long it then has to say anything at all, or it is taken to have vanished: 30 seconds by default. <see cref="TimeSpan.Zero"/> or <see cref="Timeout.InfiniteTimeSpan"/>: for ever.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">It is less than that.</exception>
    public TimeSpan KeepAliveTimeout { get; init => field = Checked(value); } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The bytes that a message of the client may have, once it is out of its compression: 1 MB by default. A longer one ends the WebSocket (1009). Messages come whole, and are kept until they have:
    /// <see cref="HttpServerLimits.MaxTotalBufferSize"/> bounds all of them together. ASP.NET Core gives them in pieces, and has no such bound.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">It is 0 or less, or more than 1 GB.</exception>
    public int MaxMessageSize { get; init => field = value is > 0 and <= MostHeld ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "No message has this size."); } = 1024 * 1024;

    internal int SecondsToAsk => SecondsOf(KeepAliveInterval);

    internal int SecondsToAnswer => SecondsOf(KeepAliveTimeout);

    private static int SecondsOf(TimeSpan time) => time == TimeSpan.Zero ? int.MaxValue : Patience.SecondsOf(time);

    private static TimeSpan Checked(TimeSpan value) =>
        value >= TimeSpan.Zero || value == Timeout.InfiniteTimeSpan ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "Nobody waits for less than no time.");
}
