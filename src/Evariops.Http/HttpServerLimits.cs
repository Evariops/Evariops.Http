using System.Runtime.CompilerServices;
using Evariops.Http.Buffers;

namespace Evariops.Http;

/// <summary>What clients may ask of a server (<see cref="HttpServerOptions.Limits"/>). What Kestrel has too has its name here, and does the same.</summary>
public sealed class HttpServerLimits
{
    private const int MostInAPath = ushort.MaxValue; // where the parameters of a route are is told in 16 bits
    private const int MostOfHeaders = 1024 * 1024;   // a head that comes byte after byte is looked at each time

    private static readonly int s_mostConnections = (int)Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (512 * 1024), 1024, int.MaxValue);

    internal static readonly HttpServerLimits Default = new HttpServerLimits().Fix(); // which has the one above, and is of many

    private bool _isFixed;

    /// <summary>A server has them: they are what they are.</summary>
    internal HttpServerLimits Fix()
    {
        _isFixed = true;
        return this;
    }

    private T InTime<T>(T value) => _isFixed ? throw new InvalidOperationException("A server has these limits already, and is built.") : value;

    /// <summary>
    /// The connections served at once, all endpoints together. One more is closed as it comes. Unless it is told otherwise, one for each 512 KB of the memory that the process may use, and 1024 at the least: a
    /// client that sends and does not read costs half of that before the server has looked at it, most of it in the kernel, and a container pays for that too. A server whose clients say little, as those of
    /// WebSockets do, may have many more.
    /// </summary>
    public int MaxConcurrentConnections { get; set => field = InTime(Positive(value)); } = s_mostConnections;

    /// <summary>
    /// The connections that one address may have of those, so that no client alone takes the places of all the others. One more is closed as it comes. An address of IPv6 counts with those that share its first
    /// 64 bits. Three quarters of <see cref="MaxConcurrentConnections"/> unless it is told otherwise. Those of <see cref="HttpServerOptions.TrustedProxies"/> may have as many as there are.
    /// </summary>
    public int? MaxConcurrentConnectionsPerAddress { get; set => field = InTime<int?>(value is { } most ? Positive(most) : null); }

    /// <summary>
    /// How long a connection may be there without a request: 130 seconds by default. Behind a proxy or a load balancer, it is to be longer than that one keeps its own, or a request may come as the connection ends.
    /// It is counted by whole seconds. <see cref="Timeout.InfiniteTimeSpan"/>: for as long as the client likes.
    /// </summary>
    public TimeSpan KeepAliveTimeout { get; set => field = InTime(value > TimeSpan.Zero || value == Timeout.InfiniteTimeSpan ? value : throw OutOfRange(value)); } = TimeSpan.FromSeconds(130);

    internal int KeepAliveSeconds => Hosting.Patience.SecondsOf(KeepAliveTimeout);

    /// <summary>
    /// The bytes that the head of a request may have, its first line included: 32 KB by default, and 1 MB at the most. A request with more gets a 431. It may have 100 fields, whatever their size.
    /// </summary>
    public int MaxRequestHeadersTotalSize { get; set => field = InTime(Positive(value, MostOfHeaders)); } = 32 * 1024;

    /// <summary>The bytes that the target of a request may have, its path and its query: 8 KB by default, and 64 KB at the most. A request with more gets a 414. The head has to have room for it too.</summary>
    public int MaxRequestLineSize { get; set => field = InTime(Positive(value, MostInAPath)); } = 8 * 1024;

    /// <summary>
    /// The bytes that the body of a request may have, whether its handler reads it whole, in JSON or piece by piece: 30,000,000 by default, and null for no bound. A request with more gets a 413, once its handler
    /// reads it. A handler may say otherwise for its own request (<see cref="HttpRequest.MaxRequestBodySize"/>).
    /// </summary>
    /// <remarks>
    /// JSON takes several times its length in memory while it is read. Ten times that is counted in <see cref="MaxTotalBufferSize"/> for a body of more than 1 MB, and a request for which there is no room gets a 503.
    /// </remarks>
    public long? MaxRequestBodySize { get; set => field = InTime(value is null or >= 0 ? value : throw OutOfRange(value)); } = 30_000_000;

    /// <summary>
    /// The bytes that the server keeps for its clients, all connections together: bodies that have not come whole, and responses that nobody has read yet. A quarter of the memory that the process may use unless it
    /// is told otherwise, and 16 MB at the least. Past that, a request that has no room gets a 503, and a response that has begun is cut. Kestrel bounds these for each connection alone.
    /// </summary>
    /// <remarks>It is of the whole process: of several servers that are told one, the least counts.</remarks>
    public long MaxTotalBufferSize { get; set => field = InTime(value > 0 ? value : throw OutOfRange(value)); } = HeldBytes.Default;

    private static int Positive(int value, int most = int.MaxValue, [CallerMemberName] string name = "") => value > 0 && value <= most ? value : throw OutOfRange(value, name);

    private static ArgumentOutOfRangeException OutOfRange(object value, [CallerMemberName] string name = "") => new(name, value, "The server cannot have this limit.");
}
