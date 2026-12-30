using System.Net;

namespace Evariops.Http;

/// <summary>What went wrong, and is not its client's doing (<see cref="HttpServerOptions.Failed"/>).</summary>
public sealed class ServerFailure
{
    internal ServerFailure(Exception exception, Exchange? exchange, IPEndPoint? client)
    {
        Exception = exception;
        Client = client;
        if (exchange is null)
            return;
        Verb = exchange.Verb;
        Path = System.Text.Encoding.ASCII.GetString(exchange.Path);
        HasBegun = exchange.HasBegun;
    }

    /// <summary>What was thrown.</summary>
    public Exception Exception { get; }

    /// <summary>The client whose connection it was, where that is known.</summary>
    public IPEndPoint? Client { get; }

    /// <summary>The method of the request whose handler failed, or null: it was that of none.</summary>
    public Verb? Verb { get; }

    /// <summary>Its path (<see cref="Exchange.Path"/>), without its query, which may tell secrets.</summary>
    public string? Path { get; }

    /// <summary>Whether its response had begun: the client sees that it is not whole. Otherwise it got a 500.</summary>
    public bool HasBegun { get; }

    /// <summary>All of it, for a log.</summary>
    public override string ToString() => Verb is null ? $"{Client}: {Exception}" : $"{Client} {Verb.ToString()!.ToUpperInvariant()} {Path}{(HasBegun ? " (its response had begun)" : "")}: {Exception}";
}
