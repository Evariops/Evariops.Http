using System.Globalization;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace Evariops.Http.Hosting;

/// <summary>
/// The logger of a server that is given none: a line for each thing on the standard error. Another thread writes them, for whoever reads that end may be slow, and a ring that waited for it would keep all its
/// connections waiting. When too many wait, those that follow are lost, and their number is written.
/// </summary>
internal sealed class StandardError : ILogger
{
    private const int MostWaiting = 1024;

    private readonly record struct Line(DateTime At, LogLevel Level, string Message, Exception? Exception);

    private readonly TextWriter? _into;
    private readonly Channel<Line> _lines = Channel.CreateBounded<Line>(new BoundedChannelOptions(MostWaiting) { SingleReader = true });
    private long _lost;
    private int _toWrite, _hasBegun;

    public static StandardError Instance { get; } = new();

    /// <param name="into">Where to write, or null: the standard error, whatever that is when a line is written.</param>
    public StandardError(TextWriter? into = null) => _into = into;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel level) => level is >= LogLevel.Information and < LogLevel.None;

    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(level))
            return;
        Interlocked.Increment(ref _toWrite);
        if (_lines.Reader.Count >= MostWaiting || !_lines.Writer.TryWrite(new Line(DateTime.UtcNow, level, formatter(state, exception), exception)))
        {
            Interlocked.Decrement(ref _toWrite);
            Interlocked.Increment(ref _lost);
            return;
        }

        if (Volatile.Read(ref _hasBegun) == 0 && Interlocked.Exchange(ref _hasBegun, 1) == 0)
            Begin();
    }

    private void Begin()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush(TimeSpan.FromSeconds(1)); // the last lines are often those that say why
        new Thread(WriteAll, maxStackSize: 256 * 1024) { IsBackground = true, Name = "Evariops.Http log" }.Start();
    }

    /// <summary>Waits for what was logged to be written, and not for ever.</summary>
    public void Flush(TimeSpan most)
    {
        long end = Environment.TickCount64 + (long)most.TotalMilliseconds;
        while (Volatile.Read(ref _toWrite) > 0 && Environment.TickCount64 < end)
            Thread.Sleep(1);
    }

    private void WriteAll()
    {
        while (_lines.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
        {
            while (_lines.Reader.TryRead(out Line line))
            {
                try
                {
                    TextWriter into = _into ?? Console.Error;
                    into.WriteLine(TextOf(line));
                    if (Interlocked.Exchange(ref _lost, 0) is > 0 and var lost)
                        into.WriteLine(TextOf(new Line(DateTime.UtcNow, LogLevel.Warning, $"{lost} lines are lost: they came faster than they are read", null)));
                }
                catch (Exception)
                {
                    // Nobody has that end any more
                }

                Interlocked.Decrement(ref _toWrite);
            }
        }
    }

    private static string TextOf(in Line line)
    {
        string level = line.Level switch { LogLevel.Information => "info ", LogLevel.Warning => "warn ", LogLevel.Error => "error", _ => "fatal" };
        string text = string.Create(CultureInfo.InvariantCulture, $"{line.At:yyyy-MM-dd'T'HH:mm:ss.fff'Z'} {level} {line.Message.ReplaceLineEndings(" ")}");
        return line.Exception is null ? text : $"{text}{Environment.NewLine}{line.Exception}";
    }
}
