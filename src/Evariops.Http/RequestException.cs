using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Evariops.Http;

/// <summary>A request that cannot be served: the status it is answered with.</summary>
/// <param name="status">The status of the response, from 200 to 999.</param>
/// <param name="reason">Why, for whoever reads the exception: the client is not told. <see cref="HttpResponse.Problem"/> and <see cref="Reply.Problem"/> tell it.</param>
/// <exception cref="ArgumentOutOfRangeException"><paramref name="status"/> is none that a response ends with.</exception>
public sealed class RequestException(int status, string reason) : Exception(reason)
{
    /// <summary>The status of the response.</summary>
    public int Status { get; } = ExchangeCore.IsStatus(status) ? status : throw new ArgumentOutOfRangeException(nameof(status), status, "No response ends with this status.");

    /// <summary>What the client is told, where it can do something about it: nothing of the application, but what it has to send.</summary>
    internal string? Detail { get; init; }

    /// <summary>Whether the client is told which WebSockets are served.</summary>
    internal bool IsOfWebSocket { get; init; }

    [DoesNotReturn]
    internal static void Throw(int status, string reason) => throw new RequestException(status, reason);

    [DoesNotReturn]
    internal static void ThrowRepeated(ReadOnlySpan<byte> name) =>
        throw new RequestException(400, "The query has a value more than once.") { Detail = $"The query has '{Encoding.UTF8.GetString(name)}' more than once." };

    [DoesNotReturn]
    internal static void ThrowTooLarge(long most) => throw new RequestException(413, "The body is too large.") { Detail = $"The body may have {most} bytes at the most." };

    /// <summary>Of a request that opens no WebSocket, where there is one.</summary>
    internal static RequestException OfWebSocket(int status, string detail) => new(status, "The request opens no WebSocket.") { Detail = detail, IsOfWebSocket = true };

    /// <summary>What its client is told, over any version of HTTP.</summary>
    internal const string NoWebSocket = "This is a WebSocket, and the request asks for none.", NoSuchWebSocket = "The version of the WebSocket has to be 13.";
}
