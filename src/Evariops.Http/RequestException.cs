using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Evariops.Http;

/// <summary>A request that cannot be served: the status it is answered with.</summary>
/// <param name="status">The status of the response.</param>
/// <param name="reason">Why, for whoever reads the exception: the client is not told. <see cref="Exchange.Problem"/> and <see cref="Reply.Problem"/> tell it.</param>
public sealed class RequestException(int status, string reason) : Exception(reason)
{
    /// <summary>The status of the response.</summary>
    public int Status { get; } = status;

    /// <summary>What the client is told, where it can do something about it: nothing of the application, but what it has to send.</summary>
    internal string? Detail { get; init; }

    [DoesNotReturn]
    internal static void Throw(int status, string reason) => throw new RequestException(status, reason);

    [DoesNotReturn]
    internal static void ThrowRepeated(ReadOnlySpan<byte> name) =>
        throw new RequestException(400, "The query has a value more than once.") { Detail = $"The query has '{Encoding.UTF8.GetString(name)}' more than once." };

    [DoesNotReturn]
    internal static void ThrowTooLarge(long most) => throw new RequestException(413, "The body is too large.") { Detail = $"The body may have {most} bytes at the most." };
}
