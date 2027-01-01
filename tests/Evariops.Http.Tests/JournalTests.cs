using System.Net;
using Evariops.Http.Hosting;
using Evariops.Http.Tests.Tls;
using Microsoft.Extensions.Logging;

namespace Evariops.Http.Tests;

/// <summary>What the server writes of itself: how much, and where when it is told nothing.</summary>
public sealed class JournalTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;

        public override long GetTimestamp() => Now.Ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    private readonly Clock _clock = new();
    private readonly Logbook _book = new();

    private static IPEndPoint Client(int number) => new(new IPAddress([10, 0, (byte)(number >> 8), (byte)number]), 1000);

    // ---- What clients bring about ------------------------------------------------------------------------------

    [Fact]
    public void Many_clients_have_one_line_a_minute_for_each_reason()
    {
        var journal = new Journal(_book, _clock);
        for (int i = 1; i <= 500; i++)
            journal.OfClient(Journal.Of.Handshake, "One.", Client(i));
        journal.OfClient(Journal.Of.Handshake, "Another.", Client(1));
        journal.OfClient(Journal.Of.Cut, "One.", Client(1));
        Assert.Equal(["The TLS handshake with 10.0.0.1:1000 failed. One.", "The TLS handshake with 10.0.0.1:1000 failed. Another.", "The connection of 10.0.0.1:1000 was cut. One."], _book.Lines.Select(static l => l.Message));

        _book.Clear();
        _clock.Now += TimeSpan.FromSeconds(59);
        journal.TellCounts();
        Assert.Empty(_book.Lines);
        _clock.Now += TimeSpan.FromSeconds(1);
        journal.TellCounts();
        journal.TellCounts();
        Assert.Equal("499 more TLS handshakes failed for that. One.", Assert.Single(_book.Lines).Message);

        // The minute begins anew
        _book.Clear();
        journal.OfClient(Journal.Of.Handshake, "One.", Client(2));
        Assert.Empty(_book.Lines);
        _clock.Now += TimeSpan.FromSeconds(60);
        journal.TellCounts();
        Assert.Equal(1L, Assert.Single(_book.Lines).Of["Count"]);
        _clock.Now += TimeSpan.FromSeconds(600);
        journal.TellCounts();
        Assert.Single(_book.Lines);
        journal.OfClient(Journal.Of.Handshake, "One.", Client(3));
        Assert.Equal("The TLS handshake with 10.0.0.3:1000 failed. One.", _book.Lines[1].Message);
    }

    /// <summary>A server that lacks something tries ten times a second, maybe at several addresses. What goes wrong in another way has its line at once.</summary>
    [Fact]
    public void What_fails_again_and_again_has_one_line_a_minute()
    {
        var journal = new Journal(_book, _clock);
        for (int i = 0; i < 590; i++)
        {
            journal.FailedAgain(new IOException("No file."));
            journal.FailedAgain(new IOException("No memory."));
            _clock.Now += TimeSpan.FromMilliseconds(100);
        }

        Assert.Equal(["No file.", "No memory."], _book.Failures.Select(static l => l.Exception!.Message));
        _clock.Now += TimeSpan.FromSeconds(1);
        journal.FailedAgain(new IOException("No file."));
        Assert.Equal(3, _book.Failures.Length);

        for (int i = 0; i < 100; i++)
            journal.FailedAgain(new IOException($"{i}"));
        Assert.Equal(103, _book.Failures.Length); // it keeps few of them, and hides none
    }

    [Fact]
    public void What_was_counted_is_told_before_the_end()
    {
        var journal = new Journal(_book, _clock);
        for (int i = 0; i < 3; i++)
            journal.OfClient(Journal.Of.Refusal, "Too many.", null);
        journal.TellCounts(isLast: true);
        Assert.Equal([(LogLevel.Warning, "The connection of a client was closed as it came. Too many."), (LogLevel.Warning, "2 more connections were closed as they came. Too many.")], _book.Lines.Select(static l => (l.Level, l.Message)));
    }

    /// <summary>Of those that come on all the threads, none is forgotten nor told twice.</summary>
    [Fact]
    public void Each_client_is_counted_once()
    {
        var journal = new Journal(_book, _clock);
        Parallel.For(0, 20_000, i =>
        {
            journal.OfClient(Journal.Of.Cut, "Slow.", Client(i));
            if (i % 100 == 0)
                journal.TellCounts(isLast: true);
        });
        journal.TellCounts(isLast: true);
        Assert.Single(_book.Named(34));
        Assert.Equal(19_999, _book.Named(35).Sum(static l => (long)l.Of["Count"]!));
    }

    [Fact]
    public void An_address_of_IPv4_is_written_as_one()
    {
        new Journal(_book, _clock).OfClient(Journal.Of.Cut, "Slow.", new IPEndPoint(IPAddress.Parse("::ffff:10.1.2.3"), 7));
        Assert.Equal("10.1.2.3:7", _book.Lines[0].Of["Client"]);
    }

    // ---- Certificates that nobody renews -------------------------------------------------------------------------

    /// <summary>One of two days, which is good from yesterday on: its last fifth begins in 14 hours and a half.</summary>
    [Fact]
    public void A_certificate_that_comes_to_its_end_is_told_of_once_a_day()
    {
        using var identity = new TestIdentity(clock: _clock);
        DateTimeOffset end = identity.Server.NotAfter;
        Assert.False(identity.Server.IsToBeRenewed());
        _clock.Now = end - TimeSpan.FromHours(10);
        Assert.False(identity.Server.IsToBeRenewed());
        _clock.Now = end - TimeSpan.FromHours(9);
        Assert.True(identity.Server.IsToBeRenewed());
        Assert.False(identity.Server.IsOver);
        Assert.False(identity.Server.IsToBeRenewed());
        _clock.Now += TimeSpan.FromHours(23);
        Assert.False(identity.Server.IsToBeRenewed());
        _clock.Now += TimeSpan.FromHours(1);
        Assert.True(identity.Server.IsToBeRenewed());
        Assert.True(identity.Server.IsOver);
    }

    // ---- The standard error -----------------------------------------------------------------------------------------

    /// <summary>An end that nobody reads until it is let go.</summary>
    private sealed class Stuck : StringWriter
    {
        public readonly ManualResetEventSlim MayWrite = new();

        public override void WriteLine(string? value)
        {
            MayWrite.Wait(TestContext.Current.CancellationToken);
            base.WriteLine(value);
        }
    }

    private static void Say(ILogger logger, LogLevel level, string message, Exception? exception = null) => logger.Log(level, 0, message, exception, static (m, _) => m);

    [Fact]
    public void Each_line_says_when_and_how_bad()
    {
        var into = new StringWriter();
        var logger = new StandardError(into);
        Say(logger, LogLevel.Debug, "nobody asks for this");
        Say(logger, LogLevel.Information, "one");
        Say(logger, LogLevel.Warning, "two\r\nerror three"); // which is no line of its own
        Say(logger, LogLevel.Error, "four", new InvalidOperationException("why"));
        logger.Flush(TimeSpan.FromSeconds(10));
        string[] lines = into.ToString().TrimEnd().Split(Environment.NewLine);
        Assert.Equal(["info  one", "warn  two error three", "error four"], lines[..3].Select(static l => l[25..]));
        Assert.All(lines[..3], static l => Assert.True(DateTime.TryParseExact(l[..24], "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", null, System.Globalization.DateTimeStyles.None, out _)));
        Assert.StartsWith("System.InvalidOperationException: why", lines[3], StringComparison.Ordinal);
    }

    /// <summary>A connection that waited for a terminal would keep others waiting.</summary>
    [Fact]
    public void Nobody_waits_for_who_reads_it_and_what_is_lost_is_told()
    {
        var into = new Stuck();
        var logger = new StandardError(into);
        long begun = Environment.TickCount64;
        for (int i = 0; i < 10_000; i++)
            Say(logger, LogLevel.Information, $"line {i}");
        Assert.True(Environment.TickCount64 - begun < 5_000);
        logger.Flush(TimeSpan.FromMilliseconds(50)); // which does not wait for ever either
        into.MayWrite.Set();
        logger.Flush(TimeSpan.FromSeconds(10));
        string[] lines = into.ToString().TrimEnd().Split(Environment.NewLine);
        int lost = int.Parse(Assert.Single(lines, static l => l.Contains(" lines are lost", StringComparison.Ordinal))[31..].Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(lost, 1, 9_999);
        Assert.Equal(10_000, lines.Length - 1 + lost);
        Assert.EndsWith("line 0", lines[0], StringComparison.Ordinal);
    }

    [Fact]
    public void It_is_that_of_a_server_unless_it_is_told_another()
    {
        Assert.Same(StandardError.Instance, new HttpServerOptions().Logger);
        Assert.Null(new HttpServerOptions { Logger = null }.Logger);
    }
}
