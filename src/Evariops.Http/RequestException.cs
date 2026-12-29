using System.Diagnostics.CodeAnalysis;

namespace Evariops.Http;

/// <summary>A request that cannot be served: the status it is answered with.</summary>
/// <param name="status">The status of the response.</param>
/// <param name="reason">Why, for whoever reads the exception: the client is not told.</param>
public sealed class RequestException(int status, string reason) : Exception(reason)
{
    /// <summary>The status of the response.</summary>
    public int Status { get; } = status;

    [DoesNotReturn]
    internal static void Throw(int status, string reason) => throw new RequestException(status, reason);

    [DoesNotReturn]
    internal static T Throw<T>(int status, string reason) => throw new RequestException(status, reason);
}
