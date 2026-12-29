using Evariops.IO.Rings.Transport;

namespace Evariops.Http.Hosting;

/// <summary>What a server gives those who listen for it.</summary>
/// <param name="Options">Its settings.</param>
/// <param name="Rings">What carries its connections, or null when .NET's sockets do.</param>
/// <param name="Stopping">Cancelled when it stops.</param>
/// <param name="Failed">Told of what goes wrong and is no client's doing.</param>
internal sealed record ListenerContext(HttpServerOptions Options, RingTransport? Rings, CancellationToken Stopping, Action<Exception> Failed);
