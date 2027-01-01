using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Evariops.Http.Hosting;

/// <summary>
/// What the server writes of itself, to the logger that it is given (<see cref="HttpServerBuilder.UseLogger"/>). What the application or the system is to answer for has a line each time. What clients bring about has
/// one for each reason and each minute at the most, however many they are: nobody fills a disk by failing.
/// </summary>
internal sealed partial class Journal(ILogger? logger, TimeProvider? clock = null)
{
    private static readonly TimeSpan s_apart = TimeSpan.FromMinutes(1);

    /// <summary>Nobody is told.</summary>
    public static readonly Journal None = new(null);

    private readonly ILogger _logger = logger is null ? NullLogger.Instance : new Guarded(logger);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    // ---- Requests ------------------------------------------------------------------------------------------------

    /// <summary>Whether anybody wants the lines of requests: it may change while the server runs.</summary>
    public bool WantsRequests => _logger.IsEnabled(LogLevel.Information);

    /// <summary>A line of a request.</summary>
    public void Tell(int id, RequestLog.Line line) => _logger.Log(LogLevel.Information, new EventId(id), line, null, static (line, _) => line.ToString());

    /// <summary>What is logged from here on is of a request, by whoever logs it, until <see cref="Leave"/>.</summary>
    public IDisposable? Enter(RequestLog request) => _logger.BeginScope(request.Scope);

    public static void Leave(IDisposable? scope)
    {
        try
        {
            scope?.Dispose();
        }
        catch (Exception)
        {
            // It is of the same logger, that nobody can be told of
        }
    }

    // ---- The life of the server ----------------------------------------------------------------------------------

    [LoggerMessage(14, LogLevel.Information, "Listening at {Address} ({Protocols})")]
    public partial void Listening(string address, string protocols);

    [LoggerMessage(15, LogLevel.Information, "io_uring is not to be had here, and .NET's sockets carry the connections: they were not asked, and do not complain. In a container, it is for its seccomp profile to allow it")]
    public partial void HasNoRings();

    [LoggerMessage(16, LogLevel.Information, "Stopping, with {Connections} connections open. Last orders, please")]
    public partial void Stopping(int connections);

    [LoggerMessage(17, LogLevel.Information, "Stopped. It was a pleasure to serve")]
    public partial void Stopped();

    [LoggerMessage(18, LogLevel.Warning, "{Connections} connections are cut, for they did not end in time")]
    public partial void CutToStop(int connections);

    // ---- What fails ----------------------------------------------------------------------------------------------

    [LoggerMessage(10, LogLevel.Error, "The handler of {Method} {Path} failed, for {Client}: {Outcome}")]
    private partial void HandlerFailed(string method, string path, string client, string outcome, Exception exception);

    [LoggerMessage(11, LogLevel.Error, "The connection of {Client} failed")]
    private partial void ConnectionFailed(string client, Exception exception);

    [LoggerMessage(12, LogLevel.Error, "The server failed at something, and goes on")]
    private partial void ServerFailed(Exception exception);

    /// <summary>What went wrong, and is no client's doing.</summary>
    /// <param name="exception">What was thrown.</param>
    /// <param name="exchange">The request whose handler threw it, if one did.</param>
    /// <param name="client">Whose connection it was, where that is known.</param>
    public void Failed(Exception exception, ExchangeCore? exchange, IPEndPoint? client)
    {
        if (exchange is not null)
        {
            HandlerFailed(exchange.Verb.ToString().ToUpperInvariant(), System.Text.Encoding.ASCII.GetString(exchange.Path), NameOf(client), // without the query, which may tell secrets
                exchange.HasStarted ? "its response had begun, and the client sees that it is not whole" : "the client got a 500", exception);
        }
        else if (client is not null)
        {
            ConnectionFailed(NameOf(client), exception);
        }
        else
        {
            ServerFailed(exception);
        }
    }

    private const int MostRepeated = 8; // that go wrong together

    private sealed class Said(string what, long at)
    {
        public readonly string What = what;
        public readonly long At = at;
    }

    private readonly Said?[] _said = new Said?[MostRepeated]; // the last ones
    private int _next = -1;

    /// <summary>What a listener or a ring lacks, or the system does not do for it. That is tried again ten times a second, and the log would say nothing else: the same words have a line each minute at the most.</summary>
    public void FailedAgain(Exception exception)
    {
        long now = _clock.GetTimestamp();
        for (int i = 0; i < _said.Length; i++)
        {
            if (Volatile.Read(ref _said[i]) is { } said && said.What == exception.Message && _clock.GetElapsedTime(said.At, now) < s_apart)
                return;
        }

        Volatile.Write(ref _said[(uint)Interlocked.Increment(ref _next) % MostRepeated], new Said(exception.Message, now));
        ServerFailed(exception);
    }

    // ---- Certificates --------------------------------------------------------------------------------------------

    [LoggerMessage(20, LogLevel.Information, "The certificate {File} is renewed: it is good until {NotAfter:u}")]
    public partial void Renewed(string file, DateTimeOffset notAfter);

    [LoggerMessage(21, LogLevel.Error, "The certificate {File} has changed, or its key, and cannot be read: the one from before stays, which is good until {NotAfter:u}")]
    public partial void NotRenewed(string file, DateTimeOffset notAfter, Exception exception);

    [LoggerMessage(22, LogLevel.Warning, "The certificate {File} is good until {NotAfter:u}, and nobody has renewed it yet")]
    public partial void ComesToItsEnd(string file, DateTimeOffset notAfter);

    [LoggerMessage(23, LogLevel.Error, "The certificate {File} is good no more, since {NotAfter:u}: clients refuse it")]
    public partial void IsOver(string file, DateTimeOffset notAfter);

    // ---- What clients bring about -----------------------------------------------------------------------------------

    [LoggerMessage(30, LogLevel.Information, "The TLS handshake with {Client} failed. {Reason}")]
    private partial void HandshakeFailed(string client, string reason);

    [LoggerMessage(31, LogLevel.Information, "{Count} more TLS handshakes failed for that. {Reason}")]
    private partial void HandshakesFailed(long count, string reason);

    [LoggerMessage(32, LogLevel.Warning, "The connection of {Client} was closed as it came. {Reason}")]
    private partial void ConnectionRefused(string client, string reason);

    [LoggerMessage(33, LogLevel.Warning, "{Count} more connections were closed as they came. {Reason}")]
    private partial void ConnectionsRefused(long count, string reason);

    [LoggerMessage(34, LogLevel.Information, "The connection of {Client} was cut. {Reason}")]
    private partial void ConnectionCut(string client, string reason);

    [LoggerMessage(35, LogLevel.Information, "{Count} more connections were cut for that. {Reason}")]
    private partial void ConnectionsCut(long count, string reason);

    public enum Of
    {
        Handshake,
        Refusal,
        Cut,
    }

    private sealed class Tally
    {
        public long Count;                 // since the last line
        public long LineAt = long.MinValue; // by the clock
    }

    private readonly Few<(Of What, string Reason), Tally> _ofClients = new(); // the reasons are the server's own words, and so many

    /// <summary>The first has its line at once, for whoever tries something and wonders. Those that follow are counted.</summary>
    /// <param name="what">What became of it.</param>
    /// <param name="reason">Why, in words of the server that no client chooses.</param>
    /// <param name="client">Where it is.</param>
    public void OfClient(Of what, string reason, IPEndPoint? client)
    {
        if (!_logger.IsEnabled(what == Of.Refusal ? LogLevel.Warning : LogLevel.Information))
            return;
        Tally tally = _ofClients.GetOrAdd((what, reason), static (_, _) => new Tally(), 0);
        if (!TryTakeLine(tally))
        {
            Interlocked.Increment(ref tally.Count);
            return;
        }

        string name = NameOf(client);
        switch (what)
        {
            case Of.Handshake:
                HandshakeFailed(name, reason);
                break;
            case Of.Refusal:
                ConnectionRefused(name, reason);
                break;
            default:
                ConnectionCut(name, reason);
                break;
        }
    }

    private bool TryTakeLine(Tally tally)
    {
        long now = _clock.GetTimestamp(), before = Volatile.Read(ref tally.LineAt);
        return (before == long.MinValue || _clock.GetElapsedTime(before, now) >= s_apart) && Interlocked.CompareExchange(ref tally.LineAt, now, before) == before;
    }

    /// <summary>Tells how many there were, once their minute is over. Called now and then.</summary>
    /// <param name="isLast">Whether the server stops, and tells all that it has.</param>
    public void TellCounts(bool isLast = false)
    {
        foreach (((Of what, string reason), Tally tally) in _ofClients.All)
        {
            if (Volatile.Read(ref tally.Count) == 0 || !(isLast || TryTakeLine(tally)))
                continue;
            long count = Interlocked.Exchange(ref tally.Count, 0);
            switch (what)
            {
                case Of.Handshake:
                    HandshakesFailed(count, reason);
                    break;
                case Of.Refusal:
                    ConnectionsRefused(count, reason);
                    break;
                default:
                    ConnectionsCut(count, reason);
                    break;
            }
        }
    }

    private static string NameOf(IPEndPoint? client) =>
        client is null ? "a client" : client.Address.IsIPv4MappedToIPv6 ? new IPEndPoint(client.Address.MapToIPv4(), client.Port).ToString() : client.ToString();

    /// <summary>A logger that fails does not bring the server down with it.</summary>
    private sealed class Guarded(ILogger inner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            try
            {
                return inner.BeginScope(state);
            }
            catch (Exception)
            {
                return null;
            }
        }

        public bool IsEnabled(LogLevel level)
        {
            try
            {
                return inner.IsEnabled(level);
            }
            catch (Exception)
            {
                return false;
            }
        }

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            try
            {
                inner.Log(level, id, state, exception, formatter);
            }
            catch (Exception)
            {
                // There is nobody left to be told
            }
        }
    }
}
