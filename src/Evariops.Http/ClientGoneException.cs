using Evariops.Http.Hosting;

namespace Evariops.Http;

/// <summary>What a handler gets of a client that has left, or was cut: nobody is told of it as a failure of the server.</summary>
internal sealed class ClientGoneException(string message, Exception? inner = null) : IOException(message, inner)
{
    /// <summary>Whether a transport failed for want of its client: whoever reads or writes for a handler throws it as one of these.</summary>
    public static bool IsBehind(Exception e) => e is not ClientGoneException && HttpEngine.IsEnd(e);
}
